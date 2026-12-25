using Microsoft.Extensions.DependencyInjection;
using Sa.Outbox;
using Sa.Outbox.Delivery;
using Sa.Outbox.PlugServices;
using Sa.Outbox.Publication;
using Sa.Outbox.Telemetry;
using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Runtime.InteropServices;

namespace Sa.Outbox.Benchmarks;

/// <summary>
/// Dependency-free measurements for the Outbox publish and delivery envelopes.
/// </summary>
/// <remarks>
/// This is deliberately not a database benchmark: it isolates the object graph the queue
/// allocates per message, which is what the struct-vs-class decision turns on. The bulk writer
/// and metadata provider are fakes, so wall time is mostly loop overhead; B/op is the number
/// that matters here.
/// </remarks>
internal static class Program
{
    private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;
    private static readonly CancellationToken None = CancellationToken.None;

    private static async Task Main()
    {
        Console.WriteLine($"Runtime : {RuntimeInformation.FrameworkDescription}");
        Console.WriteLine($"GC      : server={GCSettings.IsServerGC}, latency={GCSettings.LatencyMode}");
        Console.WriteLine($"Cores   : {Environment.ProcessorCount}");
        Console.WriteLine();

        Console.WriteLine($"{"scenario",-34} {"ops",12} {"ms",10} {"ops/s",14} {"B/op",12}");
        Console.WriteLine(new string('-', 86));

        await RunPublish();
        RunDelivery();
    }

    private static async Task RunPublish()
    {
        var writer = new NullBulkWriter();
        using var services = CreateServices(writer, false);
        var publisher = services.GetRequiredService<IOutboxMessagePublisher>();

        var messages = new RefPayload[1024];
        for (var i = 0; i < messages.Length; i++)
        {
            messages[i] = new RefPayload(i);
        }

        // Warm up the array pool and the per-publish path.
        await publisher.PublishBatchAsync(messages, tenantId: 1, options: default, None);
        Collect();

        const int PublishBatches = 1000;

        await MeasureAsync("publish/batch/ref", PublishBatches * messages.Length, async () =>
        {
            for (var i = 0; i < PublishBatches; i++)
            {
                await publisher.PublishBatchAsync(messages, tenantId: 1, options: default, None);
            }
        });

        await MeasureAsync("publish/single/ref", 1_000_000, async () =>
        {
            var payload = new RefPayload(1);
            for (var i = 0; i < 1_000_000; i++)
            {
                await publisher.PublishAsync(payload, tenantId: 1, options: default, None);
            }
        });

        var explicitOptions = new OutboxPublishOptions(TraceId: Guid.CreateVersion7());
        await MeasureAsync("publish/single/explicit-trace", 1_000_000, async () =>
        {
            var payload = new RefPayload(1);
            for (var i = 0; i < 1_000_000; i++)
                await publisher.PublishAsync(payload, 1, explicitOptions, None);
        });

        using (var activity = new Activity("publish-benchmark").SetIdFormat(ActivityIdFormat.W3C).Start())
        {
            await MeasureAsync("publish/single/ambient-trace", 1_000_000, async () =>
            {
                var payload = new RefPayload(1);
                for (var i = 0; i < 1_000_000; i++)
                    await publisher.PublishAsync(payload, 1, cancellationToken: None);
            });
        }

        var largeMessages = new LargePayload[1024];
        for (var i = 0; i < largeMessages.Length; i++)
        {
            largeMessages[i] = new LargePayload(i, default);
        }

        await publisher.PublishBatchAsync(largeMessages, tenantId: 1, options: default, None);

        await MeasureAsync("publish/batch/large-struct", PublishBatches * largeMessages.Length, async () =>
        {
            for (var i = 0; i < PublishBatches; i++)
            {
                await publisher.PublishBatchAsync(largeMessages, tenantId: 1, options: default, None);
            }
        });

        var publishableMessages = new PublishableStruct[1024];
        for (var i = 0; i < publishableMessages.Length; i++)
        {
            publishableMessages[i] = new PublishableStruct(i, TenantId: 1);
        }

        await publisher.PublishBatchAsync(publishableMessages, tenantId: 1, options: default, None);
        Collect();

        await MeasureAsync("publish/batch/struct-publishable", PublishBatches * publishableMessages.Length, async () =>
        {
            for (var i = 0; i < PublishBatches; i++)
            {
                await publisher.PublishBatchAsync(publishableMessages, tenantId: 1, options: default, None);
            }
        });

        // Exercises the tenant-deriving overloads whose class constraint was removed.
        IOutboxMessagePublisher tenantPublisher = publisher;

        await MeasureAsync("publish/batch/struct-publishable/tenant", PublishBatches * publishableMessages.Length, async () =>
        {
            for (var i = 0; i < PublishBatches; i++)
            {
                await tenantPublisher.PublishBatchAsync(publishableMessages, None);
            }
        });

        var mixed = publishableMessages.Select(static m => m with { TenantId = m.Id % 8 }).ToArray();
        await MeasureAsync("publish/batch/mixed-8", PublishBatches * mixed.Length, async () =>
        {
            for (int i = 0; i < PublishBatches; i++)
                await tenantPublisher.PublishBatchAsync(mixed, None);
        });

        await MeasureWriterAsync("publish/single/disabled", writer, false);
        await MeasureWriterAsync("publish/single/listener", writer, true);
        await MeasureWriterAsync("publish/single/async", new AsyncWriter(), false);
    }

    private static async Task MeasureWriterAsync(string name, IOutboxBulkWriter writer,
        bool enabled)
    {
        using var services = CreateServices(writer, enabled);
        var telemetry = services.GetRequiredService<OutboxTelemetry>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source == telemetry.Source,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);
        var publisher = services.GetRequiredService<IOutboxMessagePublisher>();
        var payload = new RefPayload(1);
        await publisher.PublishAsync(payload, 1, cancellationToken: None);
        const int count = 100_000;
        await MeasureAsync(name, count, async () =>
        {
            for (int i = 0; i < count; i++)
                await publisher.PublishAsync(payload, 1, cancellationToken: None);
        });
    }

    private sealed class AsyncWriter : IOutboxBulkWriter
    {
        public async ValueTask<ulong> InsertBulk<TMessage>(OutboxMessageBatch<TMessage> batch,
            object? context, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            return (ulong)batch.Count;
        }
    }

    private static ServiceProvider CreateServices(IOutboxBulkWriter writer, bool enabled)
        => new ServiceCollection()
            .AddSingleton(TimeProvider.System)
            .AddSingleton(writer)
            .AddSaOutbox(b => b.AddMetadata<RefPayload>("root", static _ => string.Empty)
                .AddMetadata<PublishableStruct>()
                .WithPublishSettings(static (_, options) => options.WithBatch1024()))
            .AddOutboxTelemetry(o => o.Enabled = enabled)
            .BuildServiceProvider();

    private static void RunDelivery()
    {
        using var services = CreateServices(new NullBulkWriter(), false);
        var factory = services.GetRequiredService<IOutboxContextFactory>();
        var part = new OutboxPartInfo(1, "root", DateTimeOffset.UnixEpoch);
        var info = new OutboxTaskDeliveryInfo(
            TaskId: 1,
            DeliveryId: 0,
            Attempt: 0,
            LastErrorId: 0,
            Status: default,
            PartInfo: part);

        var reference = new RefPayload(1);
        var value = new StructPayload(1);
        var large = new LargePayload(1, default);

        // One warm-up context, then the pool serves every iteration.
        CreateAndReturn(factory, reference, part, info);
        Collect();

        MeasureSync("delivery/context/ref", 1_000_000, () =>
        {
            for (var i = 0; i < 1_000_000; i++)
            {
                CreateAndReturn(factory, reference, part, info);
            }
        });

        MeasureSync("delivery/context/struct", 1_000_000, () =>
        {
            for (var i = 0; i < 1_000_000; i++)
            {
                CreateAndReturn(factory, value, part, info);
            }
        });

        MeasureSync("delivery/context/large-struct", 1_000_000, () =>
        {
            for (var i = 0; i < 1_000_000; i++)
            {
                CreateAndReturn(factory, large, part, info);
            }
        });
    }

    private static void CreateAndReturn<TMessage>(
        IOutboxContextFactory factory,
        TMessage payload,
        OutboxPartInfo part,
        OutboxTaskDeliveryInfo info)
    {
        var delivery = new OutboxDeliveryMessage<TMessage>(
            OutboxId: Guid.Empty,
            PayloadId: "id",
            Payload: payload,
            PartInfo: part,
            DeliveryInfo: info);

        IOutboxContextOperations<TMessage> context = factory.Create(delivery);
        context.Ok();
        factory.ReturnToPool(context);
    }

    private static void MeasureSync(string name, int operations, Action body)
    {
        var before = GC.GetTotalAllocatedBytes(precise: true);
        var stopwatch = Stopwatch.StartNew();

        body();

        stopwatch.Stop();
        Report(name, operations, stopwatch.Elapsed, GC.GetTotalAllocatedBytes(precise: true) - before);
    }

    private static async Task MeasureAsync(string name, int operations, Func<Task> body)
    {
        var before = GC.GetTotalAllocatedBytes(precise: true);
        var stopwatch = Stopwatch.StartNew();

        await body();

        stopwatch.Stop();
        Report(name, operations, stopwatch.Elapsed, GC.GetTotalAllocatedBytes(precise: true) - before);
    }

    private static void Collect()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    private static void Report(string name, long operations, TimeSpan elapsed, long allocated)
    {
        var ms = elapsed.TotalMilliseconds;
        var opsPerSecond = operations / elapsed.TotalSeconds;
        var bytesPerOp = (double)allocated / operations;

        Console.WriteLine(
            $"{name,-34} {operations.ToString("N0", Culture),12} {ms.ToString("N1", Culture),10} " +
            $"{opsPerSecond.ToString("N0", Culture),14} {bytesPerOp.ToString("N1", Culture),12}");
    }

    private sealed record RefPayload(int Id);

    private readonly record struct StructPayload(int Id);

    /// <summary>A value-type payload that supplies its own metadata.</summary>
    private readonly record struct PublishableStruct(int Id, int TenantId) : IOutboxPublishable
    {
        public string GetPayloadId() => "id";

        public int GetTenantId() => TenantId;

        public static string PartName => "root";
    }

    [System.Runtime.CompilerServices.InlineArray(64)]
    private struct LongBuffer
    {
        private long _element0;
    }

    /// <summary>~512-byte value payload: the worst case for a struct envelope.</summary>
    private readonly record struct LargePayload(int Id, LongBuffer Padding);

    /// <summary>Accepts a publish batch and allocates nothing itself.</summary>
    private sealed class NullBulkWriter : IOutboxBulkWriter
    {
        public ValueTask<ulong> InsertBulk<TMessage>(
            OutboxMessageBatch<TMessage> batch,
            object? context,
            CancellationToken cancellationToken = default)
            => new((ulong)batch.Count);
    }
}
