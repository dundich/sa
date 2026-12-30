using Microsoft.Extensions.DependencyInjection;
using Sa.Data.PostgreSql;
using Sa.Data.PostgreSql.Fixture;
using Sa.Outbox.Delivery;
using Sa.Outbox.PostgreSql;
using Sa.Outbox.PostgreSql.Configuration;
using Sa.Outbox.PostgreSql.Poison;
using Sa.Outbox.Publication;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Sa.Outbox.PostgreSqlTests.Delivery;

public sealed class ManualReaderTests(PgDataSourceFixture fixture) : IClassFixture<PgDataSourceFixture>
{
    private sealed class RejectPoison : IPgOutboxPoisonHandler
    {
        public ValueTask<PgOutboxPoisonAction> HandleAsync(PgOutboxPoisonMessage message, CancellationToken cancellationToken)
            => throw new InvalidOperationException("Poison handler failed");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClosingUnconfirmedBatch_ReleasesOnlyItsOriginals(bool failAck)
    {
        var token = TestContext.Current.CancellationToken;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSaOutboxUsingPostgreSql(pg => pg
            .WithDataSource(b => b.Options(o => o.Configure(s => s.ConnectionString = fixture.ConnectionString)))
            .WithSchema(failAck ? "failed_ack" : "no_ack")
            .WithPoisonHandler(new RejectPoison()),
            b => b.WithMetadata((_, types) => types.AddMetadata<TestMessage>("events", m => m.PayloadId))
                .WithDeliveries(d => d.AddReader<TestMessage>("pull")));
        await using var provider = services.BuildServiceProvider();
        var reader = provider.GetRequiredService<IOutboxReader<TestMessage>>();
        var publisher = provider.GetRequiredService<IOutboxMessagePublisher>();
        TestMessage[] messages = [new() { PayloadId = "one" }, new() { PayloadId = "two" }];
        Assert.Equal(2UL, await publisher.PublishBatchAsync(messages, 7, token));

        await using var first = await reader.ReadAsync(7, 1, token);
        await using var second = await reader.ReadAsync(7, 1, token);
        var abandoned = Assert.Single(first.Messages.ToArray());
        var active = Assert.Single(second.Messages.ToArray());
        Assert.Equal(7, abandoned.PartInfo.TenantId);
        Assert.Equal("events", abandoned.PartInfo.Part);
        Assert.Equal("pull", abandoned.DeliveryInfo.PartInfo.Part);
        Assert.Equal(7, abandoned.DeliveryInfo.PartInfo.TenantId);
        Assert.Same(abandoned.PartInfo.Part, active.PartInfo.Part);
        Assert.Same(abandoned.DeliveryInfo.PartInfo.Part, active.DeliveryInfo.PartInfo.Part);
        Assert.NotEqual(abandoned.DeliveryInfo.TaskId, active.DeliveryInfo.TaskId);

        // Hold both keys alive to verify explicit removal independently of GC and pool occupancy.
        var manager = provider.GetRequiredService<IOutboxStorage>().DeliveryManager(OutboxScope.DefaultKey);
        var field = manager.GetType().GetField("_originals", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(field);
        var originals = Assert.IsType<ConditionalWeakTable<IOutboxContext, byte[]>>(field.GetValue(manager));
        Assert.True(originals.TryGetValue(abandoned, out _));
        if (failAck)
        {
            abandoned.Fail(new InvalidOperationException("permanent"));
            var error = await Assert.ThrowsAsync<InvalidOperationException>(async () => await first.AckAsync(token));
            Assert.Equal("Poison handler failed", error.Message);
        }
        await first.DisposeAsync();
        Assert.False(originals.TryGetValue(abandoned, out _));
        Assert.True(originals.TryGetValue(active, out _));
        await second.AckAsync(token);
        Assert.False(originals.TryGetValue(active, out _));

        var tables = provider.GetRequiredService<PgOutboxTableSettings>();
        string sql = $"SELECT count(*) FROM {tables.GetQualifiedTaskTableName()} WHERE delivery_status_code=200";
        Assert.Equal(1L, await fixture.DataSource.ExecuteReaderFirstAsync<long>(sql, token));
    }

    [Fact]
    public async Task MixedJsonPayloads_SurvivePublicationAndReadingAcrossBufferGrowth()
    {
        var token = TestContext.Current.CancellationToken;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSaOutboxUsingPostgreSql(pg => pg
            .WithDataSource(b => b.Options(o => o.Configure(s => s.ConnectionString = fixture.ConnectionString)))
            .WithSchema("payload_roundtrip"),
            b => b.WithMetadata((_, types) => types.AddMetadata<TestMessage>("events", m => m.PayloadId))
                .WithDeliveries(d => d.AddReader<TestMessage>("pull")));
        await using var provider = services.BuildServiceProvider();
        var publisher = provider.GetRequiredService<IOutboxMessagePublisher>();
        var reader = provider.GetRequiredService<IOutboxReader<TestMessage>>();
        string?[] contents = [new string('a', 1430), new string('b', 4097), "тест 🚀\n\0", new string('c', 1024 * 1024 + 17), "", null, new string('d', 1430)];
        var messages = contents.Select((content, i) => new TestMessage
        {
            PayloadId = $"message-{i}",
            Content = content,
            TenantId = 7,
            TraceId = Guid.NewGuid()
        }).ToArray();
        var expected = messages.ToDictionary(m => m.PayloadId, m => System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(m));

        Assert.Equal((ulong)messages.Length, await publisher.PublishBatchAsync(messages, 7, token));
        await using var batch = await reader.ReadAsync(7, messages.Length, token);
        foreach (var context in batch.Messages.ToArray())
        {
            Assert.True(expected.Remove(context.PayloadId, out var original));
            Assert.Equal(original, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(context.Payload));
        }
        Assert.Empty(expected);
        await batch.AckAsync(token);
        await using var next = await reader.ReadAsync(7, messages.Length, token);
        Assert.True(next.Messages.IsEmpty);
    }

    [Fact]
    public async Task ManualGroup_PublishesRentsAndConfirmsWithoutScheduler()
    {
        var token = TestContext.Current.CancellationToken;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSaOutboxUsingPostgreSql(pg =>
        {
            pg.WithDataSource(b => b.Options(o => o.Configure(s => s.ConnectionString = fixture.ConnectionString)));
            pg.WithMessageSerializer(_ => OutboxMessageSerializer.Instance);
            pg.WithOutboxSettings((_, s) =>
            {
                s.MigrationSettings.AsBackgroundJob = false;
                s.CleanupSettings.AsBackgroundJob = false;
            });
        }, b => b.WithTenants((_, tenants) => tenants.WithTenantIds(1))
            .WithMetadata((_, types) => types.AddMetadata<TestMessage>("orders", m => m.PayloadId))
            .WithDeliveries(d => d.AddReader<TestMessage>("manual")));
        await using var provider = services.BuildServiceProvider();
        var reader = provider.GetRequiredService<IOutboxReader<TestMessage>>();
        var publisher = provider.GetRequiredService<IOutboxMessagePublisher>();
        await using var initial = await reader.ReadAsync(1, 2, token);
        Assert.True(initial.Messages.IsEmpty);

        TestMessage[] messages = [new() { PayloadId = "one", TenantId = 1 }, new() { PayloadId = "two", TenantId = 1 }];
        Assert.Equal(2UL, await publisher.PublishBatchAsync(messages, m => m.TenantId, token));
        await using var batch = await reader.ReadAsync(1, 2, token);
        Assert.Equal(2, batch.Messages.Length);
        Assert.Equal("one", batch.Messages.Span[0].Payload.PayloadId);
        await batch.AckAsync(token);
        var tables = provider.GetRequiredService<PgOutboxTableSettings>();
        string sql = $"SELECT count(*) FROM {tables.GetQualifiedTaskTableName()} WHERE delivery_status_code=200";
        Assert.Equal(2L, await fixture.DataSource.ExecuteReaderFirstAsync<long>(sql, token));
        await using var next = await reader.ReadAsync(1, 2, token);
        Assert.True(next.Messages.IsEmpty);
    }
}
