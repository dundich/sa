using Microsoft.Extensions.DependencyInjection;
using Sa.HybridFileStorage;
using Sa.HybridFileStorage.Domain;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Sa.HybridFileStorageTests;

[Collection(nameof(StorageTelemetryTests))]
public sealed class StorageTelemetryTests
{
    [Fact]
    public async Task SingleMemoryDownload_WithOnlyByteMetricsEnabled_StillCountsDelivery()
    {
        var ct = TestContext.Current.CancellationToken;
        using var provider = new ServiceCollection().AddSaInMemoryFileStorage().AddSaHybridFileStorage().BuildServiceProvider();
        var storage = provider.GetRequiredService<IHybridFileStorage>();
        var file = storage.File(FilePath.Parse("share/42/metrics.bin"));
        using var input = new MemoryStream([1, 2, 3]);
        await file.UploadAsync(input, ct);
        await file.DownloadAsync(Stream.Null, ct);

        using var root = new Activity("read").Start();
        using var listener = new MeterListener();
        long bytes = 0;
        listener.InstrumentPublished = (instrument, set) =>
        {
            if (instrument.Meter.Name == HybridStorageTelemetry.Name && instrument.Name == "sa.hybrid.bytes")
                set.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) =>
        {
            if (Activity.Current == root) bytes += value;
        });
        listener.Start();
        await file.DownloadAsync(Stream.Null, ct);
        Assert.Equal(3, bytes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Attempts_RecordBytesErrorsAndFailoverWithoutFileKeys(bool factory)
    {
        var ct = TestContext.Current.CancellationToken;
        using var root = new Activity("test").Start();
        var spans = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = static source => source.Name == HybridStorageTelemetry.Name,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.TraceId == root.TraceId) spans.Enqueue(activity);
            }
        };
        ActivitySource.AddActivityListener(listener);

        var values = new ConcurrentQueue<(string Name, long Value)>();
        using var meters = new MeterListener();
        meters.InstrumentPublished = (instrument, set) =>
        {
            if (instrument.Meter.Name == HybridStorageTelemetry.Name)
                set.EnableMeasurementEvents(instrument);
        };
        meters.SetMeasurementEventCallback<long>((instrument, value, _, _) =>
        {
            if (Activity.Current?.TraceId == root.TraceId) values.Enqueue((instrument.Name, value));
        });
        meters.SetMeasurementEventCallback<double>((instrument, _, _, _) =>
        {
            if (Activity.Current?.TraceId == root.TraceId) values.Enqueue((instrument.Name, 1));
        });
        meters.Start();

        using var provider = new ServiceCollection()
            .AddSaInMemoryFileStorage(new InMemoryFileStorageOptions { Basket = "docs", MaxSizeBytes = 1 })
            .AddSaInMemoryFileStorage(new InMemoryFileStorageOptions { Basket = "docs" })
            .AddSaHybridFileStorage().BuildServiceProvider();
        var storage = provider.GetRequiredService<IHybridFileStorage>();
        var input = new UploadFileInput { FileName = "private.txt", TenantId = 123 };
        using var stream = new MemoryStream([1, 2, 3]);
        var file = factory
            ? await storage.UploadFromFactoryAsync("docs", input, _ => ValueTask.FromResult<Stream>(new MemoryStream([1, 2, 3])), ct)
            : await storage.UploadAsync("docs", input, stream, ct);
        Assert.True(stream.CanRead);
        Assert.Equal(2, spans.Count);
        Assert.Equal(ActivityStatusCode.Error, spans.First().Status);
        Assert.Equal(true, spans.Last().GetTagItem("storage.failover"));
        Assert.Equal(1, Sum("sa.hybrid.failovers"));
        Assert.Equal(1, Sum("sa.hybrid.errors"));
        Assert.Equal(2, Sum("sa.hybrid.operations"));
        Assert.Equal(2, Sum("sa.hybrid.duration"));
        Assert.Equal(6, Sum("sa.hybrid.bytes"));

        await storage.DownloadAsync(file.Id, async (source, token) =>
        {
            byte[] buffer = new byte[1];
            Assert.Equal(1, await source.ReadAsync(buffer, token));
        }, ct);
        Assert.Equal(7, Sum("sa.hybrid.bytes"));
        Assert.Contains(spans, span => span.GetTagItem("outcome") is "not_found");
        Assert.All(spans, span => Assert.All(span.TagObjects, tag =>
            Assert.Contains(tag.Key, new[] { "storage.type", "storage.failover", "outcome" })));

        long Sum(string name) => values.Where(x => x.Name == name).Sum(x => x.Value);
    }

    [Theory]
    [InlineData("sa.hybrid.operations", false)]
    [InlineData("sa.hybrid.bytes", true)]
    [InlineData("sa.hybrid.duration", false)]
    [InlineData("started", true)]
    [InlineData("stopped", false)]
    [InlineData("sa.hybrid.errors", true)]
    [InlineData("sa.hybrid.failovers", false)]
    public async Task BrokenObserverDoesNotChangeProviderSelection(string failing, bool factory)
    {
        var ct = TestContext.Current.CancellationToken;
        using var root = new Activity("test").Start();
        int failures = 0;
        int stopped = 0;
        void Observe(string name)
        {
            if (name == failing && Activity.Current?.TraceId == root.TraceId && ++failures == 1)
                throw new InvalidOperationException("Broken observer");
        }

        using var listener = new ActivityListener
        {
            ShouldListenTo = static source => source.Name == HybridStorageTelemetry.Name,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStarted = _ => Observe("started"),
            ActivityStopped = activity =>
            {
                if (activity.TraceId == root.TraceId) stopped++;
                Observe("stopped");
            }
        };
        ActivitySource.AddActivityListener(listener);
        using var meters = new MeterListener();
        meters.InstrumentPublished = (instrument, set) =>
        {
            if (instrument.Meter.Name == HybridStorageTelemetry.Name && instrument.Name == failing)
                set.EnableMeasurementEvents(instrument);
        };
        meters.SetMeasurementEventCallback<long>((instrument, _, _, _) => Observe(instrument.Name));
        meters.SetMeasurementEventCallback<double>((instrument, _, _, _) => Observe(instrument.Name));
        meters.Start();

        bool retry = failing is "sa.hybrid.errors" or "sa.hybrid.failovers";
        var first = new InMemoryFileStorage(new() { Basket = "docs", MaxSizeBytes = retry ? 1 : 100 });
        var second = new InMemoryFileStorage(new() { Basket = "docs" });
        using var provider = new ServiceCollection()
            .AddSingleton<IFileStorage>(first).AddSingleton<IFileStorage>(second)
            .AddSaHybridFileStorage().BuildServiceProvider();
        var storage = provider.GetRequiredService<IHybridFileStorage>();
        var input = new UploadFileInput { FileName = "file.txt", TenantId = 123 };
        using var stream = new MemoryStream([1, 2, 3]);
        var file = factory
            ? await storage.UploadFromFactoryAsync("docs", input, _ => ValueTask.FromResult<Stream>(new MemoryStream([1, 2, 3])), ct)
            : await storage.UploadAsync("docs", input, stream, ct);

        Assert.Equal(1, failures);
        Assert.Equal(retry ? 2 : 1, stopped);
        Assert.Same(root, Activity.Current);
        Assert.NotNull(await (retry ? second : first).GetMetadataAsync(file.Id.ToString(), ct));
        Assert.Null(await (retry ? first : second).GetMetadataAsync(file.Id.ToString(), ct));
    }
}
