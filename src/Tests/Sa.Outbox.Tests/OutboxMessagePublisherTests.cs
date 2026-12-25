using Microsoft.Extensions.DependencyInjection;
using Sa.Outbox;
using Sa.Outbox.Exceptions;
using Sa.Outbox.IdGen;
using Sa.Outbox.Metadata;
using Sa.Outbox.PlugServices;
using Sa.Outbox.Publication;
using Sa.Outbox.Telemetry;
using System.Diagnostics.Metrics;

namespace Sa.Outbox.Tests;

/// <summary>
/// Batch slicing in <see cref="OutboxMessagePublisher"/>: the rented array is bigger than the
/// logical batch, so the bulk writer must receive the number of items actually written — not the
/// requested length.
/// </summary>
public class OutboxMessagePublisherTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ThrowingMeterListener_DoesNotChangeCommittedBatchCounts()
    {
        string meterName = Guid.NewGuid().ToString();
        using var services = new ServiceCollection().BuildServiceProvider();
        using var telemetry = new OutboxTelemetry(new OutboxTelemetryOptions { MeterName = meterName });
        using var metrics = new OutboxMetrics(services, [], telemetry);
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (instrument.Meter.Name == meterName && instrument.Name == OutboxMetrics.PublishedInstrumentName)
                current.EnableMeasurementEvents(instrument);
        };
        var measurements = new List<long>();
        listener.SetMeasurementEventCallback<long>((_, count, _, _) =>
        {
            measurements.Add(count);
            throw new InvalidOperationException("Listener failed");
        });
        listener.Start();

        var writer = new CapturingBulkWriter();
        var publisher = new OutboxMessagePublisher(
            TimeProvider.System, new OutboxIdGenerator(), writer,
            new OutboxPublishSettings { MaxBatchSize = 2 }, new MetadataConfiguration(),
            new OutboxPublisherEnvironment(Metrics: metrics));

        ulong sent = await publisher.PublishBatchAsync(["a", "b", "c"], 1, default, TestToken);

        Assert.Equal(3UL, sent);
        Assert.Equal([2L, 1L], measurements);
        Assert.Equal(["a", "b", "c"], writer.Seen.Select(m => m.Payload));
    }

    [Fact]
    public async Task Publish_CollectionReportsMoreItemsThanItYields_WritesOnlyActualItems()
    {
        var writer = new CapturingBulkWriter();
        var publisher = new OutboxMessagePublisher(
            TimeProvider.System,
            new OutboxIdGenerator(),
            writer,
            new OutboxPublishSettings { MaxBatchSize = 16 },
            new MetadataConfiguration());

        ulong sent = await publisher.PublishBatchAsync(
            new LyingCollection(["a"]),
            tenantId: 7,
            options: default,
            TestToken);

        Assert.Equal(1UL, sent);
        var only = Assert.Single(writer.Seen);
        Assert.Equal("a", only.Payload);
        Assert.Equal(7, only.TenantId);
    }

    [Fact]
    public async Task Publish_MultipleBatches_KeepsPayloadOrder()
    {
        var writer = new CapturingBulkWriter();
        var publisher = new OutboxMessagePublisher(
            TimeProvider.System,
            new OutboxIdGenerator(),
            writer,
            new OutboxPublishSettings { MaxBatchSize = 2 },
            new MetadataConfiguration());

        ulong sent = await publisher.PublishBatchAsync(["a", "b", "c"], tenantId: 1, options: default, TestToken);

        Assert.Equal(3UL, sent);
        Assert.Equal(["a", "b", "c"], writer.Seen.Select(m => m.Payload));
    }

    [Fact]
    public async Task Publish_UsesTheBatchOverload()
    {
        var writer = new BatchCapturingWriter();
        var publisher = new OutboxMessagePublisher(
            TimeProvider.System,
            new OutboxIdGenerator(),
            writer,
            new OutboxPublishSettings { MaxBatchSize = 16 },
            new MetadataConfiguration());

        ulong sent = await publisher.PublishBatchAsync(["a", "b"], tenantId: 5, options: default, TestToken);

        Assert.Equal(2UL, sent);
        Assert.Equal(2, writer.Count);
        Assert.Equal(5, writer.Part.TenantId);
        Assert.Equal(string.Empty, writer.FirstPayloadId);
    }

    [Fact]
    public async Task Publish_Batch_SharesOnePartInfo()
    {
        var writer = new CapturingBulkWriter();
        var publisher = new OutboxMessagePublisher(
            TimeProvider.System,
            new OutboxIdGenerator(),
            writer,
            new OutboxPublishSettings { MaxBatchSize = 16 },
            new MetadataConfiguration());

        await publisher.PublishBatchAsync(["a", "b"], tenantId: 1, options: default, TestToken);

        Assert.Equal(2, writer.Parts.Count);
        Assert.Equal(writer.Parts[0], writer.Parts[1]);
    }

    [Fact]
    public async Task PublishSingle_ThroughTheInterface_UsesTheSingleMessagePath()
    {
        var writer = new CapturingBulkWriter();
        IOutboxMessagePublisher publisher = new OutboxMessagePublisher(
            TimeProvider.System,
            new OutboxIdGenerator(),
            writer,
            new OutboxPublishSettings { MaxBatchSize = 16 },
            new MetadataConfiguration());

        // The 3-argument overload is a default interface method; it must delegate to the
        // 4-argument one so the publisher's single-message implementation is used.
        ulong sent = await publisher.PublishAsync("a", tenantId: 3, TestToken);

        Assert.Equal(1UL, sent);
        var only = Assert.Single(writer.Seen);
        Assert.Equal("a", only.Payload);
        Assert.Equal(3, only.TenantId);
    }

    [Fact]
    public async Task PublishSingle_WithExplicitTraceId_OverridesTheMetadataResolver()
    {
        Guid metadataId = Guid.CreateVersion7();
        Guid explicitId = Guid.CreateVersion7();

        var metadata = new MetadataConfiguration();
        metadata.AddMetadata<string>("part", m => m, _ => metadataId);

        var writer = new CapturingBulkWriter();
        var publisher = new OutboxMessagePublisher(
            TimeProvider.System,
            new OutboxIdGenerator(),
            writer,
            new OutboxPublishSettings { MaxBatchSize = 16 },
            metadata);

        ulong sent = await publisher.PublishAsync("a", tenantId: 1, new(TraceId: explicitId), TestToken);

        Assert.Equal(1UL, sent);
        Assert.Equal(explicitId, Assert.Single(writer.Seen).TraceId);
    }

    [Fact]
    public async Task PublishSingle_WithEmptyExplicitTraceId_FallsBackToTheMessageTrace()
    {
        Guid supplied = Guid.CreateVersion7();
        var writer = new CapturingBulkWriter();
        var publisher = new OutboxMessagePublisher(
            TimeProvider.System,
            new OutboxIdGenerator(),
            writer,
            new OutboxPublishSettings { MaxBatchSize = 16 },
            new MetadataConfiguration());

        // Guid.Empty is documented as "not supplied": the message's own id must win.
        await publisher.PublishAsync(
            new TraceableMessage(supplied), tenantId: 1, default(OutboxPublishOptions), TestToken);

        Assert.Equal(supplied, Assert.Single(writer.Seen).TraceId);
    }

    [Fact]
    public async Task Publish_ContextWithoutProviderCapability_ThrowsBeforeTheWrite()
    {
        var writer = new CapturingBulkWriter();
        var publisher = new OutboxMessagePublisher(
            TimeProvider.System,
            new OutboxIdGenerator(),
            writer,
            new OutboxPublishSettings { MaxBatchSize = 16 },
            new MetadataConfiguration(),
            new OutboxPublisherEnvironment(
                ProviderRegistry: new FakeRegistry("Redis", OutboxProviderCapabilities.TenantDetection)));

        await Assert.ThrowsAsync<NotSupportedException>(async () =>
            await publisher.PublishBatchAsync(["a"], tenantId: 1, options: new(Context: new object()), TestToken));

        // The writer was never called: the check runs before any storage work.
        Assert.Empty(writer.Seen);
    }

    [Fact]
    public async Task Publish_ContextWithProviderCapability_ReachesTheWriter()
    {
        var writer = new CapturingBulkWriter();
        var publisher = new OutboxMessagePublisher(
            TimeProvider.System,
            new OutboxIdGenerator(),
            writer,
            new OutboxPublishSettings { MaxBatchSize = 16 },
            new MetadataConfiguration(),
            new OutboxPublisherEnvironment(
                ProviderRegistry: new FakeRegistry("PostgreSql", OutboxProviderCapabilities.PublishContext)));

        ulong sent = await publisher.PublishBatchAsync(["a"], tenantId: 1, options: new(Context: new object()), TestToken);

        Assert.Equal(1UL, sent);
        Assert.Single(writer.Seen);
    }

    [Fact]
    public async Task Publish_NoContext_DoesNotConsultTheProviderRegistry()
    {
        var writer = new CapturingBulkWriter();
        var publisher = new OutboxMessagePublisher(
            TimeProvider.System,
            new OutboxIdGenerator(),
            writer,
            new OutboxPublishSettings { MaxBatchSize = 16 },
            new MetadataConfiguration(),
            new OutboxPublisherEnvironment(
                ProviderRegistry: new FakeRegistry("Redis", OutboxProviderCapabilities.None)));

        Assert.Equal(1UL, await publisher.PublishBatchAsync(["a"], tenantId: 1, options: default, TestToken));
    }

    [Fact]
    public async Task Publish_WithoutTraceId_StampsADistinctVersion7IdPerMessage()
    {
        var writer = new CapturingBulkWriter();
        var publisher = new OutboxMessagePublisher(
            TimeProvider.System,
            new OutboxIdGenerator(),
            writer,
            new OutboxPublishSettings { MaxBatchSize = 16 },
            new MetadataConfiguration());

        await publisher.PublishBatchAsync(["a", "b", "c"], tenantId: 1, options: default, TestToken);

        Guid[] traceIds = [.. writer.Seen.Select(m => m.TraceId)];

        Assert.Equal(3, traceIds.Distinct().Count());
        Assert.All(traceIds, id => Assert.NotEqual(Guid.Empty, id));
    }

    [Fact]
    public async Task Publish_WithMetadataTraceId_UsesTheCallerSuppliedId()
    {
        Guid supplied = Guid.CreateVersion7();
        var metadata = new MetadataConfiguration();
        metadata.AddMetadata<int>("part", m => m.ToString(), _ => supplied);

        var writer = new CapturingBulkWriter();
        var publisher = new OutboxMessagePublisher(
            TimeProvider.System,
            new OutboxIdGenerator(),
            writer,
            new OutboxPublishSettings { MaxBatchSize = 16 },
            metadata);

        await publisher.PublishBatchAsync([1, 2], tenantId: 1, options: default, TestToken);

        Assert.All(writer.Seen, m => Assert.Equal(supplied, m.TraceId));
    }

    [Fact]
    public async Task Publish_WithPublishableTraceId_UsesTheMessageId()
    {
        Guid supplied = Guid.CreateVersion7();
        var writer = new CapturingBulkWriter();
        var publisher = new OutboxMessagePublisher(
            TimeProvider.System,
            new OutboxIdGenerator(),
            writer,
            new OutboxPublishSettings { MaxBatchSize = 16 },
            new MetadataConfiguration());

        await publisher.PublishBatchAsync(
            [new TraceableMessage(supplied)],
            tenantId: 1,
            options: default,
            TestToken);

        Assert.Equal(supplied, Assert.Single(writer.Seen).TraceId);
    }

    [Fact]
    public async Task Publish_ProviderWithoutTypedMetadata_StillUsesThePublishableDefaults()
    {
        // A provider written against the untyped member only (third party, test double) predates
        // typed metadata: the publisher must fall back to the message's own IOutboxPublishable
        // values instead of failing the cast from the default interface method.
        Guid supplied = Guid.CreateVersion7();
        var writer = new CapturingBulkWriter();
        var publisher = new OutboxMessagePublisher(
            TimeProvider.System,
            new OutboxIdGenerator(),
            writer,
            new OutboxPublishSettings { MaxBatchSize = 16 },
            new UntypedMetadataProvider());

        await publisher.PublishBatchAsync(
            [new TraceableMessage(supplied)],
            tenantId: 1,
            options: default,
            TestToken);

        Assert.Equal(supplied, Assert.Single(writer.Seen).TraceId);
    }

    [Fact]
    public async Task Publish_FailingChunk_ThrowsWithTheFailedItems()
    {
        var writer = new ThrowingBulkWriter();
        var metadata = new MetadataConfiguration();
        metadata.AddMetadata<string>("part", m => m);

        var publisher = new OutboxMessagePublisher(
            TimeProvider.System,
            new OutboxIdGenerator(),
            writer,
            new OutboxPublishSettings { MaxBatchSize = 2 },
            metadata);

        var ex = await Assert.ThrowsAsync<OutboxPublishException>(async () =>
            await publisher.PublishBatchAsync(["a", "b", "c"], tenantId: 1, options: default, TestToken));

        Assert.Equal(0UL, ex.Sent);
        Assert.Equal(["a", "b"], ex.Items.Select(i => i.PayloadId));
        Assert.All(ex.Items, i => Assert.NotEqual(Guid.Empty, i.TraceId));
        Assert.IsType<InvalidOperationException>(ex.InnerException);
    }

    [Fact]
    public async Task Publish_SecondChunkFails_ReportsTheAlreadyCommittedCount()
    {
        var writer = new FailingSecondChunkWriter();
        var metadata = new MetadataConfiguration();
        metadata.AddMetadata<string>("part", m => m);

        var publisher = new OutboxMessagePublisher(
            TimeProvider.System,
            new OutboxIdGenerator(),
            writer,
            new OutboxPublishSettings { MaxBatchSize = 2 },
            metadata);

        var ex = await Assert.ThrowsAsync<OutboxPublishException>(async () =>
            await publisher.PublishBatchAsync(["a", "b", "c", "d"], tenantId: 1, options: default, TestToken));

        // The first chunk committed; only the second is reported.
        Assert.Equal(2UL, ex.Sent);
        Assert.Equal(["c", "d"], ex.Items.Select(i => i.PayloadId));
    }

    [Theory]
    [InlineData("array")]
    [InlineData("list")]
    [InlineData("enumerable")]
    public async Task Publish_GroupsInEncounterOrderAndResolvesEachMessageOnce(string kind)
    {
        var writer = new CapturingBulkWriter();
        var metadata = new MetadataConfiguration();
        metadata.AddMetadata<string>("part", m => m);
        IOutboxMessagePublisher publisher = new OutboxMessagePublisher(
            TimeProvider.System, new OutboxIdGenerator(), writer,
            new OutboxPublishSettings { MaxBatchSize = 2 }, metadata);
        string[] input = ["a", "b", "c", "d", "e"];
        IReadOnlyCollection<string> messages = kind switch
        {
            "list" => input.ToList(),
            "enumerable" => new LyingCollection(input),
            _ => input
        };
        var calls = new List<string>();
        var sent = await publisher.PublishBatchAsync(messages, message =>
        {
            calls.Add(message);
            return message is "c" or "e" ? 1 : 2;
        }, TestToken);

        Assert.Equal(5UL, sent);
        Assert.Equal(input, calls);
        Assert.Equal(["a", "b", "d", "c", "e"], writer.Seen.Select(x => (string)TestValue.Required(x.Payload)));
        Assert.Equal([2, 2, 2, 1, 1], writer.Seen.Select(x => x.TenantId));
    }

    [Fact]
    public async Task Publish_MultiTenant_LaterTenantFails_ReportsEveryAcceptedMessage()
    {
        // The tenant-grouping overload publishes one tenant at a time; the failing group's own
        // Sent count starts at zero, so the override must add what the earlier tenants accepted.
        var writer = new FailingTenantWriter(failingTenantId: 2);
        var metadata = new MetadataConfiguration();
        metadata.AddMetadata<string>("part", m => m);

        IOutboxMessagePublisher publisher = new OutboxMessagePublisher(
            TimeProvider.System,
            new OutboxIdGenerator(),
            writer,
            new OutboxPublishSettings { MaxBatchSize = 16 },
            metadata);

        string[] messages = ["a", "b", "c"];

        var ex = await Assert.ThrowsAsync<OutboxPublishException>(async () =>
            await publisher.PublishBatchAsync(messages, m => m == "c" ? 2 : 1, TestToken));

        // "a" and "b" belong to tenant 1 and were accepted; "c" is the failing group's chunk.
        Assert.Equal(2UL, ex.Sent);
        Assert.Equal(["c"], ex.Items.Select(i => i.PayloadId));
        Assert.IsType<InvalidOperationException>(ex.InnerException);
    }

    [Fact]
    public async Task Publish_MultiTenant_FirstTenantFails_ReportsZeroAccepted()
    {
        var writer = new FailingTenantWriter(failingTenantId: 1);
        var metadata = new MetadataConfiguration();
        metadata.AddMetadata<string>("part", m => m);

        IOutboxMessagePublisher publisher = new OutboxMessagePublisher(
            TimeProvider.System,
            new OutboxIdGenerator(),
            writer,
            new OutboxPublishSettings { MaxBatchSize = 16 },
            metadata);

        string[] messages = ["a", "b"];

        var ex = await Assert.ThrowsAsync<OutboxPublishException>(async () =>
            await publisher.PublishBatchAsync(messages, m => m == "a" ? 1 : 2, TestToken));

        Assert.Equal(0UL, ex.Sent);
        Assert.Equal(["a"], ex.Items.Select(i => i.PayloadId));
    }

    [Fact]
    public async Task Publish_PayloadIdResolverReturnsNull_WritesAnEmptyPayloadId()
    {
        // The resolvers are typed non-nullable, but a hand-written one can still return null and
        // the payload id column is NOT NULL: normalise instead of failing the write.
        var metadata = new MetadataConfiguration();
        metadata.AddMetadata<string>("part", _ => TestValue.Null<string>());

        var writer = new PayloadIdCapturingWriter();
        var publisher = new OutboxMessagePublisher(
            TimeProvider.System,
            new OutboxIdGenerator(),
            writer,
            new OutboxPublishSettings { MaxBatchSize = 16 },
            metadata);

        await publisher.PublishBatchAsync(["a"], tenantId: 1, options: default, TestToken);

        Assert.Equal(string.Empty, Assert.Single(writer.PayloadIds));
    }

    [Fact]
    public async Task Publish_ProviderArgumentError_IsNotWrapped()
    {
        // A wrong publish context is a programming error, not a storage outage: wrapping it would
        // hide the argument name behind "failed to publish N messages".
        var publisher = new OutboxMessagePublisher(
            TimeProvider.System,
            new OutboxIdGenerator(),
            new ArgumentThrowingWriter(),
            new OutboxPublishSettings { MaxBatchSize = 16 },
            new MetadataConfiguration());

        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await publisher.PublishBatchAsync(["a"], tenantId: 1, options: new(Context: new object()), TestToken));
    }

    private sealed class TraceableMessage(Guid traceId) : IOutboxPublishable
    {
        public static string PartName => "traceable";

        public string GetPayloadId() => "traceable";

        public int GetTenantId() => 1;

        public Guid GetTraceId() => traceId;
    }

    private sealed class FakeRegistry(string name, OutboxProviderCapabilities capabilities)
        : IOutboxProviderRegistry
    {
        public OutboxProviderDescriptor Descriptor { get; } = new() { Name = name, Capabilities = capabilities };
    }

    private sealed class CapturingBulkWriter : IOutboxBulkWriter
    {
        /// <summary>
        /// A copy, not the rented memory: the publisher clears the pooled array on return, so
        /// holding the <see cref="ReadOnlyMemory{T}"/> would read zeroed slots afterwards.
        /// </summary>
        public List<(object? Payload, int TenantId, Guid TraceId)> Seen { get; } = [];

        public List<OutboxWriteTarget> Parts { get; } = [];

        public ValueTask<ulong> InsertBulk<TMessage>(
            OutboxMessageBatch<TMessage> batch,
            object? context,
            CancellationToken cancellationToken = default)
        {
            foreach (OutboxMessageBatchItem<TMessage> message in batch.Messages.Span)
            {
                Seen.Add((
                    (object?)message.Payload,
                    batch.PartInfo.TenantId,
                    message.TraceId));
                Parts.Add(batch.PartInfo);
            }

            return new ValueTask<ulong>((ulong)batch.Count);
        }
    }

    /// <summary>Fails every batch of one tenant, so the multi-tenant grouping sees a mid-call failure.</summary>
    private sealed class FailingTenantWriter(int failingTenantId) : IOutboxBulkWriter
    {
        public ValueTask<ulong> InsertBulk<TMessage>(
            OutboxMessageBatch<TMessage> batch,
            object? context,
            CancellationToken cancellationToken = default)
        {
            if (batch.PartInfo.TenantId == failingTenantId)
            {
                throw new InvalidOperationException("storage is down");
            }

            return new ValueTask<ulong>((ulong)batch.Count);
        }
    }

    /// <summary>Records the resolved payload id, which the capturing writer does not keep.</summary>
    private sealed class PayloadIdCapturingWriter : IOutboxBulkWriter
    {
        public List<string?> PayloadIds { get; } = [];

        public ValueTask<ulong> InsertBulk<TMessage>(
            OutboxMessageBatch<TMessage> batch,
            object? context,
            CancellationToken cancellationToken = default)
        {
            foreach (OutboxMessageBatchItem<TMessage> item in batch.Messages.Span)
            {
                PayloadIds.Add(item.PayloadId);
            }

            return new ValueTask<ulong>((ulong)batch.Count);
        }
    }

    /// <summary>Fails the write; the publisher must report the batch it was trying to store.</summary>
    private sealed class ThrowingBulkWriter : IOutboxBulkWriter
    {
        public ValueTask<ulong> InsertBulk<TMessage>(
            OutboxMessageBatch<TMessage> batch,
            object? context,
            CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("storage is down");
    }

    /// <summary>Commits the first chunk, then fails the second.</summary>
    private sealed class FailingSecondChunkWriter : IOutboxBulkWriter
    {
        private int _calls;

        public ValueTask<ulong> InsertBulk<TMessage>(
            OutboxMessageBatch<TMessage> batch,
            object? context,
            CancellationToken cancellationToken = default)
        {
            if (++_calls == 2) throw new InvalidOperationException("storage is down");

            return new ValueTask<ulong>((ulong)batch.Count);
        }
    }

    /// <summary>Throws the same error an out-of-contract publish context produces.</summary>
    private sealed class ArgumentThrowingWriter : IOutboxBulkWriter
    {
        public ValueTask<ulong> InsertBulk<TMessage>(
            OutboxMessageBatch<TMessage> batch,
            object? context,
            CancellationToken cancellationToken = default)
            => throw new ArgumentException("Unsupported publish context.", nameof(context));
    }

    /// <summary>A provider written before typed metadata existed: only the untyped lookup.</summary>
    private sealed class UntypedMetadataProvider : IOutboxMessageMetadataProvider
    {
        public OutboxMessageMetadata GetMetadata(Type messageType) => OutboxMessageMetadata.Empty;
    }

    /// <summary>Implements the batch overload so the test can see whether the publisher used it.</summary>
    private sealed class BatchCapturingWriter : IOutboxBulkWriter
    {
        public int Count { get; private set; }

        public OutboxWriteTarget Part { get; private set; }

        public string? FirstPayloadId { get; private set; }

        public ValueTask<ulong> InsertBulk<TMessage>(
            OutboxMessageBatch<TMessage> batch,
            object? context,
            CancellationToken cancellationToken = default)
        {
            Count = batch.Count;
            Part = batch.PartInfo;
            FirstPayloadId = batch.Messages.Span[0].PayloadId;
            return new ValueTask<ulong>((ulong)batch.Count);
        }
    }

    /// <summary>Advertises two items but yields one — the shape a buggy custom collection has.</summary>
    private sealed class LyingCollection(string[] items) : IReadOnlyCollection<string>
    {
        public int Count => items.Length + 1;

        public IEnumerator<string> GetEnumerator() => ((IEnumerable<string>)items).GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
