using Microsoft.Extensions.DependencyInjection;
using Sa.Outbox.IdGen;
using Sa.Outbox.InMemory;
using Sa.Outbox.Metadata;
using Sa.Outbox.PlugServices;
using Sa.Outbox.Publication;
using Sa.Outbox.Serialization;
using Sa.Outbox.Telemetry;
using Sa.Outbox.Tests.InMemory;
using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Sa.Outbox.Tests;

public sealed class DetailedPublishTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    private sealed record Message(string Id, int Tenant) : IOutboxPublishable
    {
        public static string PartName => "test";
        public string GetPayloadId() => Id == "invalid" ? throw new FormatException("Invalid id") : Id;
        public int GetTenantId() => Tenant;
    }

    private static IOutboxMessagePublisher Create(IOutboxBulkWriter writer, int size = 2)
        => new OutboxMessagePublisher(TimeProvider.System, new OutboxIdGenerator(), writer,
            new OutboxPublishSettings { MaxBatchSize = size }, new MetadataConfiguration());

    [Fact]
    public async Task RepeatedInputsKeepIndicesAcrossGroupsAndStorageChunks()
    {
        using var services = InMemoryTestHost.Build(settings => settings.Capacity = 2);
        var publisher = Create(services.Writer());
        var first = new Message("same", 7);
        Message[] inputs = [first, new("same", 2), first, new("same", 7), new("same", 4)];
        var results = await publisher.PublishBatchDetailedAsync(inputs, cancellationToken: TestToken);
        Assert.Equal(inputs.Length, results.Length);
        for (int i = 0; i < inputs.Length; i++)
        {
            Assert.Equal(i, results[i].InputIndex);
            Assert.Same(inputs[i], results[i].Input);
            Assert.Equal(inputs[i].Tenant, results[i].TenantId);
        }

        Assert.Equal(2, services.Store().Count);
        Assert.Equal(OutboxPublishStatus.Accepted, results[0].Status);
        Assert.Equal(OutboxPublishStatus.Accepted, results[2].Status);
        Assert.Null(results[2].Reason);
        Assert.Null(results[2].Error);
        Assert.NotEqual(Guid.Empty, results[2].TraceId);
        Assert.Equal("same", results[2].PayloadId);
        Assert.Equal(OutboxPublishStatus.Rejected, results[3].Status);
        Assert.Equal(OutboxRejectionReason.StorageRejected, results[3].Reason);
        Assert.NotNull(results[3].Error);
        Assert.Equal(OutboxRejectionReason.NotAttempted, results[1].Reason);
        Assert.Equal(OutboxRejectionReason.NotAttempted, results[4].Reason);
        Assert.Same(results[3].Error, results[1].Error?.InnerException);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InvalidTenantOrPayloadIsAttributedBeforeAnyChunkWrite(bool tenant)
    {
        using var services = InMemoryTestHost.Build();
        var publisher = Create(services.Writer());
        Message[] inputs = [new("ok", 1), new("invalid", 1), new("tail", 2)];
        var results = await publisher.PublishBatchDetailedAsync(inputs,
            msg => tenant && msg.Id == "invalid" ? throw new FormatException("Invalid tenant") : msg.Tenant, TestToken);
        Assert.Equal(0, services.Store().Count);
        Assert.Equal(OutboxRejectionReason.NotAttempted, results[0].Reason);
        Assert.Equal(OutboxRejectionReason.InvalidInput, results[1].Reason);
        Assert.Equal(tenant ? "Invalid tenant" : "Invalid id", results[1].Error?.Message);
        Assert.Equal(OutboxRejectionReason.NotAttempted, results[2].Reason);
    }

    [Fact]
    public async Task InvalidInputAfterAcceptedChunkMarksOnlyThePublishSpanAsFailed()
    {
        using var telemetry = new OutboxTelemetry(new() { SourceName = nameof(DetailedPublishTests) });
        var spans = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source == telemetry.Source,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = spans.Add
        };
        ActivitySource.AddActivityListener(listener);
        using var host = InMemoryTestHost.Build();
        var publisher = new OutboxMessagePublisher(TimeProvider.System, new OutboxIdGenerator(),
            host.Writer(), new OutboxPublishSettings { MaxBatchSize = 1 },
            new MetadataConfiguration(), new OutboxPublisherEnvironment(Telemetry: telemetry));
        Message[] inputs = [new("ok", 1), new("invalid", 1), new("tail", 1)];

        var results = await publisher.PublishBatchDetailedAsync(inputs, cancellationToken: TestToken);

        Assert.Equal(OutboxPublishStatus.Accepted, results[0].Status);
        Assert.Equal(OutboxRejectionReason.InvalidInput, results[1].Reason);
        Assert.Equal(OutboxRejectionReason.NotAttempted, results[2].Reason);
        var failed = Assert.Single(spans, span => span.Status == ActivityStatusCode.Error);
        Assert.Equal(telemetry.Names.PublishSpanName, failed.OperationName);
        Assert.Equal("Invalid id", failed.StatusDescription);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InvalidInputCountsOnePublishErrorAndNoStorageErrors(bool tenant)
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        using var telemetry = new OutboxTelemetry(new() { MeterName = nameof(DetailedPublishTests) });
        using var metrics = new OutboxMetrics(services, [], telemetry);
        using var listener = new MeterListener();
        var errors = new List<(string Name, long Count)>();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (instrument.Meter.Name == nameof(DetailedPublishTests) && instrument.Name is "outbox.publish.errors" or "outbox.store.errors")
                current.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, n, _, _) => errors.Add((instrument.Name, n)));
        listener.Start();
        using var host = InMemoryTestHost.Build();
        var publisher = new OutboxMessagePublisher(TimeProvider.System, new OutboxIdGenerator(),
            host.Writer(), new OutboxPublishSettings { MaxBatchSize = 2 },
            new MetadataConfiguration(), new OutboxPublisherEnvironment(Metrics: metrics));
        Message[] inputs = [new("ok", 1), new("invalid", 1), new("tail", 2)];

        var results = await publisher.PublishBatchDetailedAsync(inputs,
            msg => tenant && msg.Id == "invalid" ? throw new FormatException("Invalid tenant") : msg.Tenant, TestToken);

        Assert.Equal(OutboxRejectionReason.InvalidInput, results[1].Reason);
        Assert.Equal(("outbox.publish.errors", 1L), Assert.Single(errors));
    }

    [Fact]
    public async Task SerializationFailureIdentifiesOnlyTheBadPayload()
    {
        var store = new InMemoryOutboxStore(TimeProvider.System, new InMemoryOutboxSettings());
        var writer = new InMemoryOutboxBulkWriter(store, new RejectSecond(), TimeProvider.System);
        var results = await Create(writer).PublishBatchDetailedAsync(new[] { "ok", "bad", "later" }, 1, TestToken);
        Assert.Equal(0, store.Count);
        Assert.Equal(OutboxRejectionReason.NotAttempted, results[0].Reason);
        Assert.Equal(OutboxRejectionReason.InvalidInput, results[1].Reason);
        Assert.IsType<FormatException>(results[1].Error);
        Assert.Equal(OutboxRejectionReason.NotAttempted, results[2].Reason);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CountOnlyProviderCannotIdentifyPartialWrites(bool throws)
    {
        var writer = new CountWriter(throws);
        var results = await Create(writer).PublishBatchDetailedAsync(new[] { 1, 2, 3 }, 42, TestToken);
        Assert.Equal(1, writer.Calls);
        Assert.All(results.Take(2), row =>
        {
            Assert.Equal(OutboxPublishStatus.Unknown, row.Status);
            Assert.Null(row.Reason);
            Assert.NotNull(row.Error);
        });
        Assert.Equal(OutboxRejectionReason.NotAttempted, results[2].Reason);
    }

    [Fact]
    public async Task EmptyInvalidContextAndCancellationDoNotWrite()
    {
        using var services = InMemoryTestHost.Build();
        var publisher = Create(services.Writer());
        Assert.Empty(await publisher.PublishBatchDetailedAsync(Array.Empty<int>(), 1, TestToken));
        await Assert.ThrowsAsync<NotSupportedException>(() => publisher.PublishBatchDetailedAsync(
            new[] { 1 }, 1, new OutboxPublishOptions(Context: new object()), TestToken).AsTask());
        var token = new CancellationToken(true);
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            publisher.PublishBatchDetailedAsync(new[] { 1 }, 1, token).AsTask());
        Assert.Equal(token, error.CancellationToken);
        Assert.Equal(0, services.Store().Count);
    }

    [Fact]
    public async Task BrokenProviderReportDoesNotClaimSuccess()
    {
        var results = await Create(new BrokenWriter()).PublishBatchDetailedAsync(new[] { 1, 2 }, 1, TestToken);
        Assert.All(results, row =>
        {
            Assert.Equal(OutboxPublishStatus.Unknown, row.Status);
            Assert.IsType<InvalidOperationException>(row.Error);
        });
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task CallbackCancellationUsesCallerTokenOrPreservesResults(bool tenant, bool cancelCaller)
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(caller.Token);
        var failure = new OperationCanceledException(linked.Token);
        void Fail()
        {
            if (cancelCaller) caller.Cancel();
            else linked.Cancel();
            throw failure;
        }

        var metadata = new MetadataConfiguration();
        metadata.AddMetadata<string>("part", value =>
        {
            if (!tenant && value == "bad") Fail();
            return value;
        });
        var writer = new CountWriter(false);
        var publisher = new OutboxMessagePublisher(TimeProvider.System, new OutboxIdGenerator(), writer,
            new OutboxPublishSettings { MaxBatchSize = 1 }, metadata);
        var publish = publisher.PublishBatchDetailedAsync(new[] { "ok", "bad", "later" }, value =>
        {
            if (tenant && value == "bad") Fail();
            return 1;
        }, cancellationToken: caller.Token);

        if (cancelCaller)
        {
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => publish.AsTask());
            Assert.Equal(caller.Token, error.CancellationToken);
        }
        else
        {
            var results = await publish;
            Assert.Equal(tenant ? OutboxPublishStatus.Rejected : OutboxPublishStatus.Accepted, results[0].Status);
            Assert.Equal(OutboxRejectionReason.InvalidInput, results[1].Reason);
            Assert.Same(failure, results[1].Error);
            Assert.Equal(OutboxRejectionReason.NotAttempted, results[2].Reason);
        }
        Assert.Equal(tenant ? 0 : 1, writer.Calls);
    }

    [Fact]
    public async Task CancellationDuringStorageKeepsCallerToken()
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        var publisher = Create(new BrokenWriter(caller));
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            publisher.PublishBatchDetailedAsync(new[] { 1, 2, 3 }, 1, caller.Token).AsTask());
        Assert.Equal(caller.Token, error.CancellationToken);
    }

    private sealed class BrokenWriter(CancellationTokenSource? caller = null) : IOutboxBulkWriter
    {
        public ValueTask<ulong> InsertBulk<T>(OutboxMessageBatch<T> batch, object? context,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public ValueTask<OutboxWriteResult[]> InsertBulkDetailedAsync<T>(OutboxMessageBatch<T> batch,
            object? context, CancellationToken cancellationToken = default)
        {
            if (caller is null) return ValueTask.FromResult(Array.Empty<OutboxWriteResult>());
            caller.Cancel();
            throw new OperationCanceledException(new CancellationToken(true));
        }
    }

    private sealed class RejectSecond : IOutboxMessageSerializer
    {
        public T? Deserialize<T>(Stream stream) => throw new NotSupportedException();
        public void Serialize<T>(Stream stream, T value)
        {
            if (value is "bad") throw new FormatException();
            stream.WriteByte(1);
        }
    }

    private sealed class CountWriter(bool throws) : IOutboxBulkWriter
    {
        internal int Calls { get; private set; }
        public ValueTask<ulong> InsertBulk<T>(OutboxMessageBatch<T> batch, object? context,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            return throws ? throw new IOException() : ValueTask.FromResult(1UL);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task StoreErrorsCountOneFailurePerChunk(bool throws, bool rejected)
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        using var telemetry = new OutboxTelemetry(new() { MeterName = nameof(DetailedPublishTests) });
        using var metrics = new OutboxMetrics(services, [], telemetry);
        using var listener = new MeterListener();
        long errors = 0;
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (instrument.Meter.Name == nameof(DetailedPublishTests) && instrument.Name == "outbox.store.errors")
                current.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, n, _, _) => errors += n);
        listener.Start();
        using var host = InMemoryTestHost.Build(settings => settings.Capacity = 1);
        var publisher = new OutboxMessagePublisher(TimeProvider.System, new OutboxIdGenerator(),
            rejected ? host.Writer() : new CountWriter(throws), new OutboxPublishSettings { MaxBatchSize = 2 },
            new MetadataConfiguration(), new OutboxPublisherEnvironment(Metrics: metrics));
        var results = await publisher.PublishBatchDetailedAsync(new[] { 1, 2 }, 42, TestToken);
        Assert.All(results, row => Assert.Equal(rejected ? OutboxPublishStatus.Rejected : OutboxPublishStatus.Unknown, row.Status));
        Assert.Equal(1, errors);
    }
}
