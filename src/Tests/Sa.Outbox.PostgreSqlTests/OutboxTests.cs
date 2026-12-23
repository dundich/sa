using Microsoft.Extensions.DependencyInjection;
using Sa.Data.PostgreSql.Fixture;
using Sa.Outbox.Delivery;
using Sa.Outbox.PostgreSql;
using Sa.Outbox.Publication;
using Sa.Partitional.PostgreSql;
using Sa.Schedule;

namespace Sa.Outbox.PostgreSqlTests;

public class OutBoxTests(OutBoxTests.Fixture fixture) : IClassFixture<OutBoxTests.Fixture>
{
    class SomeMessage
    {
        public string PayloadId { get; set; } = default!;
        public int TenantId { get; set; }
    }

    class SomeMessageConsumer : IBatchConsumer<SomeMessage>
    {
        static int s_Counter = 0;

        public async ValueTask ConsumeAsync(
            OutboxConsumerSettings settings,
            OutboxMessageFilter filter,
            ReadOnlyMemory<IOutboxContextOperations<SomeMessage>> messages,
            CancellationToken cancellationToken)
        {
            Interlocked.Add(ref s_Counter, messages.Length);
            await Task.Delay(100, cancellationToken);
        }

        public static int Counter => s_Counter;
    }

    public class Fixture : PgDataSourceFixture
    {
        public Fixture() : base()
        {
            Services
                .AddSaOutbox(builder => builder
                    .WithTenants((_, s) => s.WithTenantIds(1))
                    .WithDeliveries(builder => builder
                        .AddBatchConsumer<SomeMessageConsumer, SomeMessage>("test6", (_, b) =>
                        {
                            // StartImmediately: the old delivery pre-seed did this implicitly; the
                            // default InitialDelay is 10s, beyond this test's wait budget.
                            b.StartImmediately()
                             .WithInterval(TimeSpan.FromMilliseconds(100))
                             .WithMaxBatchSize(1)
                             .WithNoBatchingWindow();
                        })
                    )
                )
                .AddSaOutboxUsingPostgreSql(cfg =>
                {
                    cfg.WithDataSource(c => c.Options(ob => ob.Configure(o => o.ConnectionString = this.ConnectionString)));
                    cfg.WithOutboxSettings((_, settings) =>
                    {
                        settings.TableSettings.DatabaseSchemaName = "test";
                        settings.CleanupSettings.DropPartsAfterRetention = TimeSpan.FromDays(1);
                    });
                    cfg.WithMessageSerializer(OutboxMessageSerializer.Instance);
                })
            ;
        }
    }


    IServiceProvider ServiceProvider => fixture.ServiceProvider;


    [Fact]
    public async Task OutBoxTest()
    {
        Console.WriteLine(fixture.ConnectionString);

        // start cron schedules
        var scheduler = ServiceProvider.GetRequiredKeyedService<IScheduler>(OutboxScope.DefaultKey);
        int i = await scheduler.StartAsync(CancellationToken.None);
        Assert.True(i > 0);

        // start delivery message
        var publisher = ServiceProvider.GetRequiredService<IOutboxMessagePublisher>();

        ulong total = await publisher.PublishBatchAsync(
        [
            new SomeMessage { TenantId = 1 },
            new SomeMessage { TenantId = 1 },
            new SomeMessage { TenantId = 1 },
            new SomeMessage { TenantId = 1 }
        ], 1, TestContext.Current.CancellationToken);

        Assert.True(total > 0);

        await Migrate();

        // delay for consume
        int j = 0;
        while (SomeMessageConsumer.Counter < (int)total && j++ < 10)
        {
            // delay for consume
            await Task.Delay(300, TestContext.Current.CancellationToken);
        }

        await scheduler.StopAsync(TestContext.Current.CancellationToken);

        Assert.True(SomeMessageConsumer.Counter > 0);
    }

    private async Task Migrate()
    {
        var migrationService = ServiceProvider.GetRequiredKeyedService<IPartitionMigrationService>(OutboxScope.DefaultKey);
        bool r = await migrationService.WaitMigrationAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.True(r, "none migration");
    }
}
