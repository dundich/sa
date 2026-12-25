using Microsoft.Extensions.DependencyInjection;
using Sa.Data.PostgreSql.Fixture;
using Sa.Outbox.Delivery;
using Sa.Outbox.PostgreSql;
using Sa.Outbox.PostgreSql.Configuration;
using Sa.Outbox.PostgreSql.Poison;
using Sa.Outbox.PostgreSql.Tracking;
using Sa.Outbox.Publication;

namespace Sa.Outbox.PostgreSqlTests.Delivery;

public sealed class DeliveryPoisonTimeoutTests(PgDataSourceFixture fixture) : IClassFixture<PgDataSourceFixture>
{
    private sealed class TimeoutHandler : IPgOutboxPoisonHandler
    {
        public TaskCanceledException Failure { get; } = new("poison sink timed out");

        public ValueTask<PgOutboxPoisonAction> HandleAsync(PgOutboxPoisonMessage message, CancellationToken cancellationToken)
            => throw Failure;
    }

    private sealed class Consumer : IBatchConsumer<TestMessage>
    {
        public ValueTask ConsumeAsync(OutboxConsumerSettings settings, OutboxMessageFilter filter,
            ReadOnlyMemory<IOutboxContextOperations<TestMessage>> messages, CancellationToken cancellationToken)
        {
            foreach (var message in messages.Span)
            {
                if (message.PayloadId == "bad") message.Fail(new InvalidOperationException("permanent"));
                else message.Ok();
            }
            return ValueTask.CompletedTask;
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task LocalHandlerTimeoutFailsCycleAndLeavesEntireBatchUnconfirmed(int degree)
    {
        var ct = TestContext.Current.CancellationToken;
        var handler = new TimeoutHandler();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSaOutbox(b => b.WithTenants((_, tenants) => tenants.WithTenantIds(1))
            .WithMetadata((_, metadata) => metadata.AddMetadata<TestMessage>("part", m => m.PayloadId))
            .WithDeliveries(d => d.AddBatchConsumer<Consumer, TestMessage>("timeout", (_, settings) => settings
                .WithSingleIteration().WithMaxBatchSize(2).WithNoBatchingWindow()
                .WithPerTenantTimeout(TimeSpan.Zero).WithPerTenantMaxDegreeOfParallelism(degree))))
            .AddSaOutboxUsingPostgreSql(pg => pg.WithDataSource(ds => ds.Options(o => o.Configure(s => s.ConnectionString = fixture.ConnectionString)))
                .WithMessageSerializer(_ => OutboxMessageSerializer.Instance).WithSchema($"poison_timeout_{degree}")
                .WithPoisonHandler(handler));
        await using var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<IOutboxMessagePublisher>().PublishBatchAsync(
            [new TestMessage { PayloadId = "good" }, new TestMessage { PayloadId = "bad" }], 1, ct);
        var settings = Assert.IsType<OutboxConsumerSettings>(provider.GetRequiredService<IOutboxConsumerManager>().GetSettings("timeout"));
        var processor = provider.GetRequiredService<IDeliveryProcessor>();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => processor.ProcessMessages<TestMessage>(settings, ct));
        Assert.Same(handler.Failure, error.InnerException);
        Assert.False(ct.IsCancellationRequested);

        var tracker = provider.GetRequiredService<IPgOutboxMessageTracker>();
        foreach (var id in new[] { "good", "bad" })
        {
            var trace = Assert.Single(await tracker.GetAsync(id, 1, cancellationToken: ct));
            var task = Assert.Single(trace.Deliveries);
            Assert.Equal(DeliveryStatusCode.Processing, task.StatusCode);
            Assert.Equal(0, task.Attempt);
            Assert.Empty(await tracker.GetHistoryAsync(id, 1, cancellationToken: ct));
        }
    }
}
