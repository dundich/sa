using Microsoft.Extensions.DependencyInjection;
using Sa.Data.PostgreSql.Fixture;
using Sa.Outbox.Delivery;
using Sa.Outbox.PostgreSql;
using Sa.Outbox.Publication;
using Sa.Schedule;

namespace Sa.Outbox.PostgreSqlTests;

public class OutboxTwoGroupsTests(OutboxTwoGroupsTests.Fixture fixture)
    : IClassFixture<OutboxTwoGroupsTests.Fixture>
{
    class SomeMessage
    {
        public string PayloadId { get; } = Guid.NewGuid().ToString();
        public int TenantId { get; set; }
    }

    class SomeMessageConsumerGr1 : IBatchConsumer<SomeMessage>
    {
        public static int Counter;

        public async ValueTask ConsumeAsync(
            OutboxConsumerSettings settings,
            OutboxMessageFilter filter,
            ReadOnlyMemory<IOutboxContextOperations<SomeMessage>> messages,
            CancellationToken cancellationToken)
        {
            Interlocked.Add(ref Counter, messages.Length);
            await Task.Delay(100, cancellationToken);
        }
    }

    class SomeMessageConsumerGr2 : IBatchConsumer<SomeMessage>
    {
        public static int Counter;

        public async ValueTask ConsumeAsync(
            OutboxConsumerSettings settings,
            OutboxMessageFilter filter,
            ReadOnlyMemory<IOutboxContextOperations<SomeMessage>> messages,
            CancellationToken cancellationToken)
        {
            Interlocked.Add(ref Counter, messages.Length);
            await Task.Delay(100, cancellationToken);
        }
    }

    public class Fixture : PgDataSourceFixture
    {
        public Fixture() : base()
        {
            Services
                .AddSaOutbox(builder => builder
                    .WithTenants((_, s) => s.WithTenantIds(1, 2))
                    .WithDeliveries(deliveryBuilder => deliveryBuilder

                        .AddBatchConsumer<SomeMessageConsumerGr1, SomeMessage>("test_gr1", (_, b) =>
                        {
                            // StartImmediately: the old delivery pre-seed did this implicitly; the
                            // default InitialDelay is 10s, beyond this test's wait budget.
                            b.StartImmediately()
                             .WithInterval(TimeSpan.FromMilliseconds(100))
                             .WithNoBatchingWindow();
                        })
                        .AddBatchConsumerSingleton<SomeMessageConsumerGr2, SomeMessage>("test_gr2", (_, b) =>
                        {
                            b.StartImmediately()
                             .WithInterval(TimeSpan.FromMilliseconds(100))
                             .WithNoBatchingWindow();
                        })
                    )
                )
                .AddSaOutboxUsingPostgreSql(cfg =>
                {
                    cfg.WithDataSource(c => c.Options(ob => ob.Configure(o => o.ConnectionString = this.ConnectionString)));
                    cfg.WithOutboxSettings((_, settings) =>
                    {
                        settings.TableSettings.DatabaseSchemaName = "test_gr";
                        settings.CleanupSettings.DropPartsAfterRetention = TimeSpan.FromDays(1);
                    });
                    cfg.WithMessageSerializer(OutboxMessageSerializer.Instance);
                });
        }
    }

    IServiceProvider ServiceProvider => fixture.ServiceProvider;

    [Fact]
    public async Task OutBox_TwoGroups_ShouldProcessSeparately()
    {
        Console.WriteLine(fixture.ConnectionString);

        SomeMessageConsumerGr1.Counter = 0;
        SomeMessageConsumerGr2.Counter = 0;

        var scheduler = ServiceProvider.GetRequiredKeyedService<IScheduler>(OutboxScope.DefaultKey);
        int startedSchedules = await scheduler.StartAsync(CancellationToken.None);
        Assert.True(startedSchedules >= 2, "Ожидалось как минимум 2 расписания (по одному на группу)");

        var publisher = ServiceProvider.GetRequiredService<IOutboxMessagePublisher>();
        var messages = new[]
        {
            new SomeMessage { TenantId = 1 },
            new SomeMessage { TenantId = 1 },
            new SomeMessage { TenantId = 2 },
            new SomeMessage { TenantId = 1 }
        };

        ulong total = await publisher.PublishBatchAsync(messages, m => m.TenantId, TestContext.Current.CancellationToken);


        int attempts = 0;
        const int maxAttempts = 20;
        while ((SomeMessageConsumerGr1.Counter < (int)total
            || SomeMessageConsumerGr2.Counter < (int)total) && attempts++ < maxAttempts)
        {
            await Task.Delay(400, TestContext.Current.CancellationToken);
        }

        await Task.Delay(200, TestContext.Current.CancellationToken);

        await scheduler.StopAsync(TestContext.Current.CancellationToken);

        Assert.Equal((int)total, SomeMessageConsumerGr1.Counter);
        Assert.Equal((int)total, SomeMessageConsumerGr2.Counter);
    }
}
