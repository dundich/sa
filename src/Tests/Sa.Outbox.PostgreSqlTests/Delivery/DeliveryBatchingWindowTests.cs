using Microsoft.Extensions.DependencyInjection;
using Sa.Outbox.Delivery;
using Sa.Outbox.Publication;

namespace Sa.Outbox.PostgreSqlTests.Delivery;

public class DeliveryBatchingWindowTests(DeliveryBatchingWindowTests.Fixture fixture)
    : IClassFixture<DeliveryBatchingWindowTests.Fixture>
{
    class TestMessageConsumer : IBatchConsumer<TestMessage>
    {
        public async ValueTask ConsumeAsync(
            OutboxConsumerSettings settings,
            OutboxMessageFilter filter,
            ReadOnlyMemory<IOutboxContextOperations<TestMessage>> messages,
            CancellationToken cancellationToken)
        {
            Console.WriteLine(messages.Length);
            await Task.Delay(100, cancellationToken);
        }
    }

    public class Fixture : OutboxPostgreSqlFixture<IDeliveryProcessor>
    {
        public Fixture() : base()
        {
            Services
                .AddSaOutbox(b => b
                    .WithTenants((_, s) => s.WithTenantIds(1, 2))
                    .WithDeliveries(builder => builder
                        .AddBatchConsumer<TestMessageConsumer, TestMessage>("test3", (_, s) =>
                        {
                            s.WithBatchingWindow(TimeSpan.FromMinutes(3));
                        })
                )
            );
        }

        public OutboxConsumerSettings OutboxSettings
            => TestValue.Required(ServiceProvider.GetRequiredService<IOutboxConsumerManager>().GetSettings("test3"));

        public IOutboxMessagePublisher Publisher => ServiceProvider.GetRequiredService<IOutboxMessagePublisher>();
    }


    private IDeliveryProcessor Sub => fixture.Sub;


    [Fact]
    public async Task Deliver_Process_MustBe_Work()
    {
        Console.Write(fixture.ConnectionString);


        var cnt = await fixture.Publisher.PublishAsync(
            new TestMessage { PayloadId = "11", Content = "Message 1", TenantId = 1 },
            tenantId: 1,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(cnt > 0);

        cnt = await fixture.Publisher.PublishAsync(
            new TestMessage { PayloadId = "12", Content = "Message 2", TenantId = 2 },
            tenantId: 2,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(cnt > 0);


        var result = await Sub.ProcessMessages<TestMessage>(fixture.OutboxSettings, CancellationToken.None);
        Assert.Equal(0, result);


        var immediate = fixture.OutboxSettings with { BatchingWindow = TimeSpan.Zero };

        result = await Sub.ProcessMessages<TestMessage>(immediate, CancellationToken.None);
        Assert.True(result > 0);
    }
}
