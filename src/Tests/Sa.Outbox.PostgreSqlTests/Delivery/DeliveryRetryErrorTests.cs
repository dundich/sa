using Microsoft.Extensions.DependencyInjection;
using Sa.Outbox.Delivery;
using Sa.Outbox.PostgreSql.Configuration;
using Sa.Outbox.Publication;

namespace Sa.Outbox.PostgreSqlTests.Delivery;

public class DeliveryRetryErrorTests(DeliveryRetryErrorTests.Fixture fixture)
    : IClassFixture<DeliveryRetryErrorTests.Fixture>
{
    public class TestException(string message) : Exception(message) { }

    class TestMessageConsumer : IBatchConsumer<TestMessage>
    {
        private static readonly TestException s_err = new("test same error");

        public async ValueTask ConsumeAsync(
            OutboxConsumerSettings settings,
            OutboxMessageFilter filter,
            ReadOnlyMemory<IOutboxContextOperations<TestMessage>> messages,
            CancellationToken cancellationToken)
        {
            await Task.Delay(100, cancellationToken);
            foreach (var msg in messages.Span)
            {
                msg.Warn(s_err, "test");
            }
        }
    }


    public class Fixture : OutboxPostgreSqlFixture<IDeliveryProcessor>
    {
        public Fixture() : base()
        {
            Services
                .AddSaOutbox(builder => builder
                    .WithTenants((_, ts) => ts.WithTenantIds(1))
                    .WithDeliveries(builder => builder
                        .AddBatchConsumer<TestMessageConsumer, TestMessage>("test4", (_, s) =>
                        {
                            s.WithBatchingWindow(TimeSpan.Zero)
                                .WithNoLockDuration()
                                .WithLockRenewal(TimeSpan.FromMilliseconds(10))
                                .WithMaxDeliveryAttempts(MaxDeliveryAttempts);

                        })
                    )
                );
        }

        public IOutboxMessagePublisher Publisher => ServiceProvider.GetRequiredService<IOutboxMessagePublisher>();

        public const int MaxDeliveryAttempts = 2;

        public OutboxConsumerSettings OutboxSettings
            => TestValue.Required(ServiceProvider.GetRequiredService<IOutboxConsumerManager>().GetSettings("test4"));
    }



    private IDeliveryProcessor Sub => fixture.Sub;

    private PgOutboxTableSettings TableSettings => fixture.ServiceProvider.GetRequiredService<PgOutboxTableSettings>();


    [Fact]
    public async Task Deliver_RetriesOnErrorProcess_MustBe_Logged_501()
    {
        Console.Write(fixture.ConnectionString, TestContext.Current.CancellationToken);

        List<TestMessage> messages = [new TestMessage { PayloadId = "1", Content = "Message 1", TenantId = 1 }];

        ulong cnt = await fixture.Publisher.PublishBatchAsync(messages, m => m.TenantId, TestContext.Current.CancellationToken);
        Assert.True(cnt > 0);


        cnt = 0;
        while (cnt < Fixture.MaxDeliveryAttempts)
        {
            await Task.Delay(300, TestContext.Current.CancellationToken);

            await Sub.ProcessMessages<TestMessage>(fixture.OutboxSettings, CancellationToken.None);
            long attempt = await GetDeliveries();
            if (attempt > Fixture.MaxDeliveryAttempts)
            {
                cnt++;
            }
        }

        long errCount = await fixture.DataSource.ExecuteReaderFirstAsync<long>(
            $"SELECT COUNT(*) FROM {TableSettings.Error.TableName}",
            TestContext.Current.CancellationToken);

        Assert.Equal(1L, errCount);

        var sql =
            $"""
                SELECT {TableSettings.Delivery.Fields.DeliveryId} from {TableSettings.Delivery.TableName} 
                WHERE {TableSettings.Delivery.Fields.DeliveryStatusCode} = {(int)DeliveryStatusCode.MaximumAttemptsError}
            """;

        var delivery_id = await fixture.DataSource.ExecuteReaderFirstAsync<long>(sql, TestContext.Current.CancellationToken);
        Assert.NotEqual(0, delivery_id);

        var outbox_delivery_id = await fixture.DataSource.ExecuteReaderFirstAsync<long>($"""
            SELECT {TableSettings.TaskQueue.Fields.DeliveryId} FROM  {TableSettings.TaskQueue.TableName} 
            WHERE {TableSettings.TaskQueue.Fields.DeliveryStatusCode} = {(int)DeliveryStatusCode.MaximumAttemptsError}
         """, TestContext.Current.CancellationToken);

        Assert.Equal(delivery_id, outbox_delivery_id);
    }

    private Task<long> GetDeliveries() => fixture.DataSource.ExecuteReaderFirstAsync<long>(
        $"""
            SELECT COUNT({TableSettings.Delivery.Fields.DeliveryId}) 
            FROM {TableSettings.Delivery.TableName}
        """, TestContext.Current.CancellationToken);

}
