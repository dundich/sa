using Microsoft.Extensions.DependencyInjection;
using Sa.Data.PostgreSql.Fixture;
using Sa.Outbox.Delivery;
using Sa.Outbox.PlugServices;
using Sa.Outbox.PostgreSql.Tracking;

namespace Sa.Outbox.PostgreSqlTests.Delivery;

public sealed class FinishDeliveryRangeTests(PgDataSourceFixture fixture) : IClassFixture<PgDataSourceFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(1);
    private readonly FixedTimeProvider _clock = new(new(2026, 8, 1, 12, 0, 0, TimeSpan.Zero));

    private async Task PublishAsync(IServiceProvider services, int count, string prefix)
    {
        var messages = Enumerable.Range(0, count)
            .Select(i => new TestMessage { PayloadId = $"{prefix}-{i}", TenantId = 1 })
            .ToArray();
        await TestOutboxHost.PublishAsync(services, messages, m => m.PayloadId, 1, "part", _clock.Now, Ct);
        _clock.Now = _clock.Now.AddMinutes(1);
    }

    [Fact]
    public async Task SparseReversedIds_OnlyFinishSelectedTasksAcrossSqlChunks()
    {
        await using var services = TestOutboxHost.Build(fixture.ConnectionString, "ack_sparse", _clock);
        var manager = services.GetRequiredService<IOutboxDeliveryManager>();
        // Each half spans a full 1024-row SQL chunk and a one-row tail.
        var buffer = new IOutboxContextOperations<TestMessage>[2050];
        await PublishAsync(services, buffer.Length, "sparse");
        var filter = TestOutboxHost.Filter("g1", "sparse", _clock.Now);
        Assert.Equal(buffer.Length, await manager.RentDelivery<TestMessage>(buffer, Lease, filter, Ct));

        foreach (var item in buffer) item.Ok();
        var selected = buffer.Where((_, i) => i % 2 == 0).Reverse().ToArray();
        var remaining = buffer.Where((_, i) => i % 2 != 0).ToArray();
        Assert.Equal(selected.Length, await manager.ReturnDelivery<TestMessage>(selected, filter, Ct));
        Assert.Equal(remaining.Length, await manager.ReturnDelivery<TestMessage>(remaining, filter, Ct));
    }

    [Fact]
    public async Task MixedIds_FinishOldReplaysAndNewTasksInOneChunk()
    {
        await using var services = TestOutboxHost.Build(fixture.ConnectionString, "ack_mixed", _clock);
        var manager = services.GetRequiredService<IOutboxDeliveryManager>();
        await PublishAsync(services, 1, "original");
        var first = TestOutboxHost.Filter("g1", "first", _clock.Now);
        var original = new IOutboxContextOperations<TestMessage>[1];
        Assert.Equal(1, await manager.RentDelivery<TestMessage>(original, Lease, first, Ct));
        original[0].Ok();
        Assert.Equal(1, await manager.ReturnDelivery<TestMessage>(original, first, Ct));

        var maintenance = services.GetRequiredService<IPgOutboxMessageMaintenance>();
        Assert.Equal(1, (await maintenance.RequeueAsync("original-0", 1, cancellationToken: Ct)).Created);
        _clock.Now = _clock.Now.AddDays(10);
        await PublishAsync(services, 1, "fresh");
        var mixed = TestOutboxHost.Filter("g1", "mixed", _clock.Now);
        var buffer = new IOutboxContextOperations<TestMessage>[2];
        Assert.Equal(2, await manager.RentDelivery<TestMessage>(buffer, Lease, mixed, Ct));
        Assert.True(buffer[0].DeliveryInfo.TaskId < 0);
        Assert.True(buffer[1].DeliveryInfo.TaskId > 0);
        foreach (var item in buffer) item.Ok();
        Assert.Equal(2, await manager.ReturnDelivery<TestMessage>(buffer, mixed, Ct));
    }

    [Fact]
    public async Task PartialLeaseLoss_OnlyFinishesTasksStillOwnedByTheCaller()
    {
        await using var services = TestOutboxHost.Build(fixture.ConnectionString, "ack_lease", _clock);
        var manager = services.GetRequiredService<IOutboxDeliveryManager>();
        await PublishAsync(services, 3, "lease");
        var first = TestOutboxHost.Filter("g1", "first", _clock.Now);
        var batch = new IOutboxContextOperations<TestMessage>[3];
        Assert.Equal(3, await manager.RentDelivery<TestMessage>(batch, Lease, first, Ct));

        _clock.Now = _clock.Now.AddMinutes(2);
        var second = TestOutboxHost.Filter("g1", "second", _clock.Now);
        var reclaimed = new IOutboxContextOperations<TestMessage>[1];
        Assert.Equal(1, await manager.RentDelivery<TestMessage>(reclaimed, Lease, second, Ct));
        Assert.Equal(batch[0].DeliveryInfo.TaskId, reclaimed[0].DeliveryInfo.TaskId);

        foreach (var item in batch) item.Ok();
        Assert.Equal(2, await manager.ReturnDelivery<TestMessage>(batch, first, Ct));
        reclaimed[0].Ok();
        Assert.Equal(1, await manager.ReturnDelivery<TestMessage>(reclaimed, second, Ct));
    }
}
