using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Sa.Data.PostgreSql.Fixture;
using Sa.Outbox.Delivery;
using Sa.Outbox.PostgreSql;
using Sa.Outbox.PostgreSql.Configuration;
using Sa.Outbox.PostgreSql.Tracking;
using Sa.Outbox.Publication;

namespace Sa.Outbox.PostgreSqlTests.Delivery;

public sealed class DeliveryLeaseLossTests(PgDataSourceFixture fixture) : IClassFixture<PgDataSourceFixture>
{
    private const string Group = "lease_loss";

    private sealed class Probe
    {
        public required Func<OutboxMessageFilter, Task<int>> StealAsync { get; init; }
        public int Rented { get; set; }
        public int Stolen { get; set; }
        public bool CancellationObserved { get; set; }
    }

    private sealed class Consumer(Probe probe) : IBatchConsumer<TestMessage>
    {
        public async ValueTask ConsumeAsync(OutboxConsumerSettings settings, OutboxMessageFilter filter,
            ReadOnlyMemory<IOutboxContextOperations<TestMessage>> messages, CancellationToken cancellationToken)
        {
            if (filter.TenantId == 1)
            {
                probe.Rented = messages.Length;
                probe.Stolen = await probe.StealAsync(filter);
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    probe.CancellationObserved = true;
                }
            }

            // Even a consumer returning success after cancellation cannot commit the remaining row.
            foreach (var message in messages.Span) message.Ok();
        }
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    public async Task LeaseLossCancelsOnlyTheAffectedBatchBeforeFinish(int degree, bool stealBoth)
    {
        var ct = TestContext.Current.CancellationToken;
        var schema = $"lease_{degree}_{(stealBoth ? "all" : "one")}";
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(sp => new Probe
        {
            // The test controls the competing worker independently of the consumer being cancelled.
            StealAsync = filter => StealAsync(sp.GetRequiredService<PgOutboxTableSettings>(), filter, stealBoth, ct)
        });
        services.AddSaOutbox(b => b.WithTenants((_, tenants) => tenants.WithTenantIds(1, 2))
            .WithMetadata((_, metadata) => metadata.AddMetadata<TestMessage>("part", m => m.PayloadId))
            .WithDeliveries(d => d.AddBatchConsumer<Consumer, TestMessage>(Group, (_, settings) => settings
                .WithSingleIteration().WithMaxBatchSize(2).WithNoBatchingWindow()
                .WithLockDuration(TimeSpan.FromMinutes(1)).WithLockRenewal(TimeSpan.FromMilliseconds(50))
                .WithPerTenantMaxDegreeOfParallelism(degree))))
            .AddSaOutboxUsingPostgreSql(pg => pg.WithDataSource(ds => ds.Options(o => o.Configure(s => s.ConnectionString = fixture.ConnectionString)))
                .WithMessageSerializer(_ => OutboxMessageSerializer.Instance).WithSchema(schema));
        await using var provider = services.BuildServiceProvider();
        var publisher = provider.GetRequiredService<IOutboxMessagePublisher>();
        await publisher.PublishBatchAsync(
            [new TestMessage { PayloadId = "first" }, new TestMessage { PayloadId = "second" }], 1, ct);
        await publisher.PublishAsync(new TestMessage { PayloadId = "healthy" }, 2, ct);

        var settings = Assert.IsType<OutboxConsumerSettings>(provider.GetRequiredService<IOutboxConsumerManager>().GetSettings(Group));
        var processor = provider.GetRequiredService<IDeliveryProcessor>();
        Assert.Equal(1, await processor.ProcessMessages<TestMessage>(settings, ct));
        var probe = provider.GetRequiredService<Probe>();
        Assert.Equal(2, probe.Rented);
        Assert.Equal(stealBoth ? 2 : 1, probe.Stolen);
        Assert.True(probe.CancellationObserved);
        Assert.False(ct.IsCancellationRequested);
        var tracker = provider.GetRequiredService<IPgOutboxMessageTracker>();
        foreach (var id in new[] { "first", "second" })
        {
            var trace = Assert.Single(await tracker.GetAsync(id, 1, cancellationToken: ct));
            var task = Assert.Single(trace.Deliveries);
            Assert.Equal(DeliveryStatusCode.Processing, task.StatusCode);
            Assert.Equal(0, task.Attempt);
            Assert.Empty(await tracker.GetHistoryAsync(id, 1, cancellationToken: ct));
        }
        var healthy = Assert.Single(await tracker.GetAsync("healthy", 2, cancellationToken: ct));
        Assert.Equal(DeliveryStatusCode.Ok, Assert.Single(healthy.Deliveries).StatusCode);
    }

    private async Task<int> StealAsync(PgOutboxTableSettings tables, OutboxMessageFilter filter, bool stealBoth,
        CancellationToken cancellationToken)
    {
        var fields = tables.TaskQueue.Fields;
        await using var db = await fixture.DataSource.OpenDbConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand($"""
            UPDATE {tables.GetQualifiedTaskTableName()} SET {fields.TaskTransactId} = 'other-worker'
            WHERE {fields.TenantId} = 1 AND {fields.TaskTransactId} = @owner
              AND (@both OR {fields.MsgPayloadId} = 'first')
            """, db);
        command.Parameters.AddWithValue("owner", filter.TransactId);
        command.Parameters.AddWithValue("both", stealBoth);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
