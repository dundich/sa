using Microsoft.Extensions.DependencyInjection;
using Sa.HybridFileStorage;
using Sa.HybridFileStorage.Domain;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Sa.HybridFileStorageTests;

public sealed class StorageTelemetryTests
{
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
}
