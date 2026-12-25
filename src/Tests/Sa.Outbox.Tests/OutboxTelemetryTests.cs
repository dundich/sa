using Microsoft.Extensions.DependencyInjection;
using Sa.Outbox.Exceptions;
using Sa.Outbox.IdGen;
using Sa.Outbox.Metadata;
using Sa.Outbox.PlugServices;
using Sa.Outbox.Publication;
using Sa.Outbox.Telemetry;
using System.Diagnostics;

namespace Sa.Outbox.Tests;

/// <summary>
/// The OpenTelemetry surface: span names and hierarchy on the publish path, the trace id a message
/// inherits from the ambient activity, the runtime naming of the source and spans, and the
/// conversion helpers that keep the outbox <see cref="Guid"/> equal to the W3C trace id.
/// </summary>
public partial class OutboxTelemetryTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task BrokenSpanStart_PreservesPublication(bool batch, bool store, bool sampling)
    {
        using var request = new Activity("request").SetIdFormat(ActivityIdFormat.W3C).Start();
        using var telemetry = CreateTelemetry();
        var target = store ? telemetry.Names.StoreSpanName : telemetry.Names.PublishSpanName;
        int failures = 0;
        void Fail(string name)
        {
            if (name != target) return;
            failures++;
            throw new InvalidOperationException("Tracing failed");
        }

        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source == telemetry.Source,
            Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
            {
                if (sampling) Fail(options.Name);
                return ActivitySamplingResult.AllData;
            },
            ActivityStarted = span =>
            {
                if (!sampling) Fail(span.OperationName);
            },
        };
        ActivitySource.AddActivityListener(listener);
        var writer = new CapturingWriter();
        var publisher = CreatePublisher(writer, telemetry);
        string[] payloads = batch ? [.. Enumerable.Range(1, 17).Select(i => $"item-{i}")] : ["single"];
        ulong sent = batch
            ? await publisher.PublishBatchAsync(payloads, 7, default, TestToken)
            : await publisher.PublishAsync(payloads[0], 7, default, TestToken);

        Assert.Equal(batch && store ? 2 : 1, failures);
        Assert.Equal((ulong)payloads.Length, sent);
        Assert.Equal(payloads, writer.Seen.Select(item => item.Payload));
        Assert.All(writer.Seen, item =>
        {
            Assert.Equal(request.TraceId.ToHexString(), item.TraceId.ToString("N"));
            if (!store) Assert.Equal(request.SpanId.ToHexString(), item.ParentSpanId.ToString("x16"));
        });
        Assert.Same(request, Activity.Current);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ThrowingActivityStopped_PreservesPublishResult(bool batch, bool failWrite)
    {
        using var request = new Activity("request").Start();
        using var telemetry = CreateTelemetry();
        var stopped = new List<string>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source == telemetry.Source,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                stopped.Add(activity.OperationName);
                throw new InvalidOperationException("Listener failed");
            },
        };
        ActivitySource.AddActivityListener(listener);
        var writer = new CapturingWriter { Failure = failWrite ? new IOException("Storage failed") : null };
        var publisher = CreatePublisher(writer, telemetry);

        Task<ulong> Publish() => batch
            ? publisher.PublishBatchAsync(["a", "b"], 7, default, TestToken).AsTask()
            : publisher.PublishAsync("a", 7, default, TestToken).AsTask();

        int count = batch ? 2 : 1;
        if (failWrite)
        {
            var error = await Assert.ThrowsAsync<OutboxPublishException>(Publish);
            Assert.Same(writer.Failure, error.InnerException);
            Assert.Equal(0UL, error.Sent);
            Assert.Equal(count, error.Items.Count);
            Assert.Empty(writer.Seen);
        }
        else
        {
            Assert.Equal((ulong)count, await Publish());
            Assert.Equal(count, writer.Seen.Count);
        }

        Assert.Equal([telemetry.Names.StoreSpanName, telemetry.Names.PublishSpanName], stopped);
        Assert.Same(request, Activity.Current);
    }

    [Fact]
    public async Task Publish_EmitsPublishAndStoreSpans_AndStampsTheirTraceIdOnEveryMessage()
    {
        using var telemetry = CreateTelemetry();
        using var collector = new ActivityCollector(telemetry);
        var writer = new CapturingWriter();
        var publisher = CreatePublisher(writer, telemetry);

        await publisher.PublishBatchAsync(["a", "b"], tenantId: 7, options: default, TestToken);

        Activity publish = collector.Single(telemetry.Names.PublishSpanName);
        Assert.Equal(ActivityKind.Producer, publish.Kind);
        Assert.Equal("orders", publish.GetTagItem("outbox.part"));
        Assert.Equal(7, publish.GetTagItem("outbox.tenant_id"));
        Assert.Equal(2, publish.GetTagItem("messaging.batch.message_count"));

        Activity store = collector.Single(telemetry.Names.StoreSpanName);
        Assert.Equal("insert", store.GetTagItem("outbox.operation"));
        Assert.Equal("billing", store.GetTagItem("outbox.provider"));
        Assert.Equal(2, store.GetTagItem("messaging.batch.message_count"));
        Assert.Equal(publish.SpanId, store.ParentSpanId);

        string traceHex = publish.TraceId.ToHexString();
        Assert.All(writer.Seen, item =>
        {
            Assert.Equal(traceHex, item.TraceId.ToString("N"));
            Assert.Equal(publish.SpanId.ToHexString(), item.ParentSpanId.ToString("x16", System.Globalization.CultureInfo.InvariantCulture));
            Assert.Equal((byte)publish.ActivityTraceFlags, item.Flags);
        });
    }

    [Fact]
    public async Task PublishSingle_WithExplicitTraceId_KeepsItEvenThoughTheSpanHasAnotherTrace()
    {
        using var telemetry = CreateTelemetry();
        using var collector = new ActivityCollector(telemetry);
        var writer = new CapturingWriter();
        var publisher = CreatePublisher(writer, telemetry);

        Guid explicitId = Guid.CreateVersion7();
        await publisher.PublishAsync("a", tenantId: 1, options: new(TraceId: explicitId), TestToken);

        Assert.Equal(explicitId, Assert.Single(writer.Seen).TraceId);
        Assert.Equal(0, writer.Seen[0].ParentSpanId);
        Assert.Equal(0, writer.Seen[0].Flags);
        Assert.NotEqual(
            explicitId.ToString("N"),
            collector.Single(telemetry.Names.PublishSpanName).TraceId.ToHexString());
    }

    [Fact]
    public async Task Publish_WithoutTelemetry_UsesTheAmbientW3CTraceId()
    {
        // An HTTP request (or any instrumented caller) is the ambient activity: the outbox must
        // stamp its trace id even when no outbox span of its own is sampled.
        using var request = new Activity("GET /orders").SetIdFormat(ActivityIdFormat.W3C).Start();
        Assert.NotNull(request);

        var writer = new CapturingWriter();
        var publisher = CreatePublisher(writer, telemetry: null);

        await publisher.PublishAsync("a", tenantId: 1, options: default, cancellationToken: TestToken);

        Assert.Equal(
            request.TraceId.ToHexString(),
            Assert.Single(writer.Seen).TraceId.ToString("N"));
    }

    [Fact]
    public async Task Publish_InsideAnAmbientActivity_SharesItsTraceIdAcrossTheBatch()
    {
        using var request = new Activity("GET /orders").SetIdFormat(ActivityIdFormat.W3C).Start();
        Assert.NotNull(request);

        var writer = new CapturingWriter();
        var publisher = CreatePublisher(writer, telemetry: null);

        await publisher.PublishBatchAsync(["a", "b"], tenantId: 1, options: default, TestToken);

        string traceHex = request.TraceId.ToHexString();
        Assert.Equal(2, writer.Seen.Count);
        Assert.All(writer.Seen, item => Assert.Equal(traceHex, item.TraceId.ToString("N")));
    }

    [Fact]
    public async Task Publish_WithTelemetryDisabled_EmitsNothingAndKeepsTheAmbientTraceId()
    {
        using var request = new Activity("GET /orders").SetIdFormat(ActivityIdFormat.W3C).Start();
        Assert.NotNull(request);

        using var telemetry = CreateTelemetry(enabled: false);
        using var collector = new ActivityCollector(telemetry);
        var writer = new CapturingWriter();
        var publisher = CreatePublisher(writer, telemetry);

        await publisher.PublishBatchAsync(["a"], tenantId: 1, options: default, TestToken);

        Assert.Empty(collector.Started);
        Assert.Equal(
            request.TraceId.ToHexString(),
            Assert.Single(writer.Seen).TraceId.ToString("N"));
    }

    [Fact]
    public void StartConsume_ContinuesThePublishTrace()
    {
        using var telemetry = CreateTelemetry();
        using var collector = new ActivityCollector(telemetry);

        Guid traceId = Guid.CreateVersion7();
        var context = new FakeOutboxContext<string>("payload-1", attempt: 3) { TraceId = traceId };

        using Activity? consume = telemetry.StartConsume(context);

        Assert.NotNull(consume);
        Assert.Equal(ActivityKind.Consumer, consume.Kind);
        Assert.Equal(telemetry.Names.MessageSpanName, consume.OperationName);
        Assert.Equal(traceId.ToString("N"), consume.TraceId.ToHexString());
        Assert.Equal(traceId.ToString("N"), consume.GetTagItem("outbox.trace_id"));
        Assert.Equal("payload-1", consume.GetTagItem("messaging.message.id"));
        Assert.Equal(3, consume.GetTagItem("outbox.attempt"));
        Assert.Equal("part-1", consume.GetTagItem("outbox.part"));
        Assert.Single(collector.Started);
    }

    [Fact]
    public void StartConsume_WithEmptyTraceId_StartsARootSpan()
    {
        using var telemetry = CreateTelemetry();
        using var collector = new ActivityCollector(telemetry);
        var context = new FakeOutboxContext<string>("payload-1") { TraceId = Guid.Empty };

        using Activity? consume = telemetry.StartConsume(context);

        Assert.NotNull(consume);
        Assert.NotEqual(default, consume.TraceId);
        Assert.Equal(default, consume.ParentSpanId);
        Assert.Null(consume.GetTagItem("outbox.trace_id"));
        Assert.Single(collector.Started);
    }

    [Fact]
    public void Names_DeriveFromTheRuntimeApplicationName_WhenNotConfigured()
    {
        using var telemetry = new OutboxTelemetry();

        string application = telemetry.Names.ApplicationName;
        Assert.False(string.IsNullOrWhiteSpace(application));
        Assert.Equal(
            OutboxTelemetryNames.ResolveApplicationName(),
            application);

        Assert.Equal($"{application}.Sa.Outbox", telemetry.Names.SourceName);
        Assert.Equal($"{application}.outbox.publish", telemetry.Names.PublishSpanName);
        Assert.Equal($"{application}.outbox.store", telemetry.Names.StoreSpanName);
        Assert.Equal($"{application}.outbox.message", telemetry.Names.MessageSpanName);
        Assert.Equal(telemetry.Names.SourceName, telemetry.Source.Name);
    }

    [Fact]
    public void Names_UseTheConfiguredApplicationName_AndKeepExplicitNames()
    {
        OutboxTelemetryNames names = OutboxTelemetryNames.Resolve(new OutboxTelemetryOptions
        {
            ApplicationName = "Billing.Api",
            StoreSpanName = "billing.store",
        });

        Assert.Equal("Billing.Api.Sa.Outbox", names.SourceName);
        Assert.Equal("Billing.Api.outbox.publish", names.PublishSpanName);
        Assert.Equal("billing.store", names.StoreSpanName);
        Assert.Equal("Billing.Api.outbox.message", names.MessageSpanName);
    }

    [Fact]
    public void Names_ApplicationNameParameterOverridesTheOptions()
    {
        OutboxTelemetryNames names = OutboxTelemetryNames.Resolve(
            new OutboxTelemetryOptions { ApplicationName = "Ignored" },
            applicationName: "Worker");

        Assert.Equal("Worker", names.ApplicationName);
        Assert.Equal("Worker.outbox.publish", names.PublishSpanName);
    }

    [Fact]
    public void Names_RejectABlankApplicationNameOverride()
    {
        Assert.Throws<ArgumentException>(() =>
            OutboxTelemetryNames.Resolve(new OutboxTelemetryOptions(), applicationName: " "));
    }

    [Fact]
    public void WithPrefix_DerivesEveryNameFromOnePrefix()
    {
        var options = new OutboxTelemetryOptions().WithPrefix(" Billing.Api ");
        OutboxTelemetryNames names = OutboxTelemetryNames.Resolve(options);

        Assert.Equal("Billing.Api", options.ApplicationName);
        Assert.Equal("Billing.Api.Sa.Outbox", names.SourceName);
        Assert.Equal("Billing.Api.outbox.publish", names.PublishSpanName);
        Assert.Equal("Billing.Api.outbox.store", names.StoreSpanName);
        Assert.Equal("Billing.Api.outbox.message", names.MessageSpanName);
    }

    [Fact]
    public void WithPrefix_KeepsNamesThatWereSetExplicitly()
    {
        var options = new OutboxTelemetryOptions { StoreSpanName = "custom.store" }
            .WithPrefix("Billing.Api");

        Assert.Equal("custom.store", options.StoreSpanName);
        Assert.Equal(
            "Billing.Api.outbox.publish",
            OutboxTelemetryNames.Resolve(options).PublishSpanName);
    }

    [Fact]
    public void WithPrefix_RejectsABlankPrefix()
    {
        var options = new OutboxTelemetryOptions();

        Assert.Throws<ArgumentNullException>(() => options.WithPrefix(TestValue.Null<string>()));
        Assert.Throws<ArgumentException>(() => options.WithPrefix(" "));
        Assert.Null(options.ApplicationName);
    }

    [Fact]
    public void TraceIds_RoundTripThroughHexAndActivity()
    {
        Guid traceId = Guid.CreateVersion7();

        string hex = OutboxTraceIds.ToHex(traceId);
        Assert.Equal(32, hex.Length);
        Assert.Equal(traceId, OutboxTraceIds.FromHex(hex));
        Assert.Equal(traceId, OutboxTraceIds.FromHex(traceId.ToString()));

        ActivityTraceId activityTraceId = OutboxTraceIds.ToActivityTraceId(traceId);
        Assert.Equal(traceId, OutboxTraceIds.ToGuid(activityTraceId));
        Assert.Equal(hex, activityTraceId.ToHexString());

        Assert.Equal(string.Empty, OutboxTraceIds.ToHex(Guid.Empty));
        Assert.Equal(default, OutboxTraceIds.ToActivityTraceId(Guid.Empty));
    }

    [Fact]
    public void TryFromHex_RejectsIdsThatAreNot128Bit()
    {
        // A 64-bit id cannot be a W3C trace id: padding or hashing it would produce an id the
        // emitting system cannot look up, which is worse than having none.
        Assert.False(OutboxTraceIds.TryFromHex("a1b2c3d4e5f60718", out Guid parsed));
        Assert.Equal(Guid.Empty, parsed);

        Assert.False(OutboxTraceIds.TryFromHex("req-2024-abc123", out _));
        Assert.False(OutboxTraceIds.TryFromHex(null, out _));
        Assert.False(OutboxTraceIds.TryFromHex("  ", out _));

        // W3C requires a non-zero trace id; the rest of this class maps Guid.Empty to "no trace".
        Assert.False(OutboxTraceIds.TryFromHex(new string('0', 32), out Guid zero));
        Assert.Equal(Guid.Empty, zero);
        Assert.False(OutboxTraceIds.TryFromHex(Guid.Empty.ToString("D"), out _));
    }

    [Fact]
    public void ToParentContext_RejectsAnEmptyTraceId()
        => Assert.Throws<ArgumentException>(() => OutboxTraceIds.ToParentContext(Guid.Empty));

    [Fact]
    public void AddOutboxTelemetry_RegistersTheConfiguredNames()
    {
        var services = new ServiceCollection();
        services.AddOutboxTelemetry(o =>
        {
            o.ApplicationName = "Billing.Api";
            o.PublishSpanName = "billing.publish";
        });

        services.AddSaOutbox();

        using ServiceProvider provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        var telemetry = provider.GetRequiredService<OutboxTelemetry>();

        Assert.Equal("Billing.Api.Sa.Outbox", telemetry.Source.Name);
        Assert.Equal("billing.publish", telemetry.Names.PublishSpanName);
        Assert.Equal("Billing.Api.outbox.store", telemetry.Names.StoreSpanName);
    }

    [Fact]
    public void AddOutboxTelemetry_RejectsABlankNameAtRegistration()
    {
        var services = new ServiceCollection();

        Assert.Throws<ArgumentException>(() =>
            services.AddOutboxTelemetry(o => o.PublishSpanName = " "));

        Assert.Throws<ArgumentException>(() =>
            services.AddOutboxTelemetry(o => o.ApplicationName = " "));
    }

    [Fact]
    public void AddSaOutbox_DefaultAndKeyedResolveTheSamePublisher()
    {
        var services = new ServiceCollection();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IOutboxBulkWriter>(new CapturingWriter());

        services.AddSaOutbox();

        using ServiceProvider provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });

        IOutboxMessagePublisher publisher = provider.GetRequiredService<IOutboxMessagePublisher>();
        IOutboxMessagePublisher traceable =
            provider.GetRequiredKeyedService<IOutboxMessagePublisher>(OutboxScope.DefaultKey);

        Assert.Same(publisher, traceable);
    }

    [Fact]
    public void AddSaOutbox_PreservesCustomPublisher()
    {
        var services = new ServiceCollection();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IOutboxBulkWriter>(new CapturingWriter());
        services.AddKeyedSingleton<IOutboxMessagePublisher>(
            OutboxScope.DefaultKey,
            new CustomPublisher());

        services.AddSaOutbox();

        using ServiceProvider provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });

        Assert.IsType<CustomPublisher>(provider.GetRequiredService<IOutboxMessagePublisher>());
    }

    /// <summary>A third-party implementation of the unified publication contract.</summary>
    private sealed class CustomPublisher : IOutboxMessagePublisher
    {
        public ValueTask<ulong> PublishAsync<TMessage>(TMessage message, int tenantId,
            OutboxPublishOptions options = default, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(0UL);

        public ValueTask<ulong> PublishBatchAsync<TMessage>(
            IReadOnlyCollection<TMessage> messages,
            int tenantId,
            OutboxPublishOptions options = default,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(0UL);
    }

    private static OutboxTelemetry CreateTelemetry(bool enabled = true)
        => new(new OutboxTelemetryOptions
        {
            ApplicationName = $"Test.{Guid.CreateVersion7():N}",
            Enabled = enabled,
        });

    private static OutboxMessagePublisher CreatePublisher(CapturingWriter writer, OutboxTelemetry? telemetry)
    {
        var metadata = new MetadataConfiguration();
        metadata.AddMetadata<string>("orders", m => m);

        return new OutboxMessagePublisher(
            TimeProvider.System,
            new OutboxIdGenerator(),
            writer,
            new OutboxPublishSettings { MaxBatchSize = 16 },
            metadata,
            new OutboxPublisherEnvironment(
                ProviderRegistry: null,
                Telemetry: telemetry,
                ScopeKey: "billing"));
    }

    private sealed class CapturingWriter : IOutboxBulkWriter
    {
        public Exception? Failure { get; init; }

        public List<(string Payload, int TenantId, Guid TraceId, long ParentSpanId, byte Flags)> Seen { get; } = [];

        public ValueTask<ulong> InsertBulk<TMessage>(
            OutboxMessageBatch<TMessage> batch,
            object? context,
            CancellationToken cancellationToken = default)
        {
            if (Failure is not null) throw Failure;
            foreach (OutboxMessageBatchItem<TMessage> message in batch.Messages.Span)
            {
                Seen.Add((
                    message.Payload?.ToString() ?? string.Empty,
                    batch.PartInfo.TenantId,
                    message.TraceId, message.ParentSpanId, message.TraceFlags));
            }

            return new ValueTask<ulong>((ulong)batch.Count);
        }
    }

    /// <summary>
    /// Listens to the source of one telemetry instance. Tests that use a collector give the
    /// instance a unique application name: the default source name is shared by every outbox in the
    /// process, so a bare instance would also see activities from tests running in parallel.
    /// </summary>
    private sealed class ActivityCollector : IDisposable
    {
        private readonly ActivityListener _listener;
        private readonly List<Activity> _started = [];

        public ActivityCollector(OutboxTelemetry telemetry)
        {
            string sourceName = telemetry.Source.Name;

            _listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == sourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                SampleUsingParentId = (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStarted = activity =>
                {
                    lock (_started)
                    {
                        _started.Add(activity);
                    }
                },
            };

            ActivitySource.AddActivityListener(_listener);
        }

        public IReadOnlyList<Activity> Started
        {
            get
            {
                lock (_started)
                {
                    return [.. _started];
                }
            }
        }

        public Activity Single(string operationName)
            => Assert.Single(Started, a => a.OperationName == operationName);

        public void Dispose() => _listener.Dispose();
    }
}
