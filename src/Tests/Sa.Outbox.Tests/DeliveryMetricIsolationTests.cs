using Sa.Outbox.Delivery;
using Sa.Outbox.Telemetry;
using Sa.Outbox.Tests.InMemory;
using System.Diagnostics.Metrics;

namespace Sa.Outbox.Tests;

public sealed class DeliveryMetricIsolationTests
{
    [Theory]
    [InlineData("outbox.deliver.batch.size")]
    [InlineData("outbox.deliver.attempts")]
    public void FailingHistogramDoesNotUnbalanceInflight(string failing)
    {
        using var meter = new Meter(Guid.NewGuid().ToString());
        var metrics = new OutboxInstruments(meter, new(), "test");
        int failures = 0;
        List<long> deltas = [];
        using var broken = Listen(failing, _ =>
        {
            failures++;
            throw new InvalidOperationException();
        });
        using var healthy = Listen("outbox.deliver.inflight", deltas.Add);
        IOutboxContextOperations<string>[] messages = [new FakeOutboxContext<string>("one"), new FakeOutboxContext<string>("two")];
        using (metrics.Handler<string>(InMemoryTestHost.Filter<string>("test"), messages))
        {
            Assert.Equal([2L], deltas);
        }
        Assert.True(failures > 0);
        Assert.Equal([2L, -2L], deltas);

        MeterListener Listen(string name, Action<long> record)
        {
            var listener = new MeterListener();
            listener.InstrumentPublished = (instrument, set) =>
            {
                if (instrument.Meter == meter && instrument.Name == name) set.EnableMeasurementEvents(instrument);
            };
            listener.SetMeasurementEventCallback<long>((_, value, _, _) => record(value));
            listener.Start();
            return listener;
        }
    }
}
