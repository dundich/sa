using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Sa.Outbox;
using Sa.Outbox.Delivery;
using Sa.Outbox.PlugServices;
using Sa.Outbox.PostgreSql;
using Sa.Outbox.PostgreSql.Commands;
using Sa.Outbox.PostgreSql.Configuration;
using Sa.Outbox.PostgreSql.Poison;
using Sa.Outbox.Serialization;

namespace Sa.Outbox.PostgreSqlTests;

/// <summary>
/// Builds an isolated outbox provider over the test database for focused integration tests. Every
/// caller gets its own schema, so lazy table creation and lazy partitions start from a clean slate
/// without depending on test execution order.
/// </summary>
internal static class TestOutboxHost
{
    public static ServiceProvider Build(
        string connectionString,
        string schema,
        TimeProvider? timeProvider = null,
        IPgOutboxPoisonHandler? poisonHandler = null,
        IOutboxContextFactory? contextFactory = null,
        IOutboxMessageSerializer? serializer = null,
        bool automaticMigration = true,
        string? messageSequence = null,
        IFailRentedCommand? failRentedCommand = null,
        bool protectMessages = false,
        bool expireMessages = false,
        int? maxCachedRetryIds = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);

        if (timeProvider is not null)
            services.AddSingleton(timeProvider);

        services.AddSaOutboxUsingPostgreSql(configuration =>
        {
            configuration
                .WithDataSource(builder => builder.Options(options =>
                    options.Configure(dataSource => dataSource.ConnectionString = connectionString)))
                .WithMessageSerializer(_ => serializer ?? OutboxMessageSerializer.Instance)
                .WithOutboxSettings((_, pg) =>
                {
                    pg.TableSettings.WithSchema(schema);
                    if (maxCachedRetryIds.HasValue) pg.ConsumeSettings.MaxCachedRetryIds = maxCachedRetryIds.Value;
                    if (messageSequence is not null) pg.TableSettings.Message.Fields.MsgSeq = messageSequence;
                    pg.MigrationSettings.AsBackgroundJob = automaticMigration;
                });

            if (expireMessages) configuration.WithPartitions(p => p.Message.ByDay().DropAfter(TimeSpan.Zero));
            if (protectMessages) configuration.WithPartitions(p => p.Message.DropAfter(TimeSpan.Zero).RequireCompletedDeliveries());
            if (poisonHandler is not null)
                configuration.WithPoisonHandler(poisonHandler);
        });

        if (contextFactory is not null)
            services.AddSingleton(contextFactory);

        if (failRentedCommand is not null)
            services.AddKeyedSingleton(OutboxScope.DefaultKey, failRentedCommand);

        return services.BuildServiceProvider();
    }

    public static OutboxMessageFilter Filter(
        string consumerGroup,
        string transactId,
        DateTimeOffset now,
        int tenantId = 1,
        string part = "part",
        TimeSpan? lookback = null)
    {
        DateTimeOffset dayStart = new(now.UtcDateTime.Date, TimeSpan.Zero);

        return new OutboxMessageFilter
        {
            TransactId = transactId,
            ConsumerGroupId = consumerGroup,
            PayloadType = nameof(TestMessage),
            TenantId = tenantId,
            Part = part,
            FromDate = dayStart - (lookback ?? TimeSpan.FromDays(7)),
            ToDate = now,
            NowDate = now,
        };
    }

    public static async Task PublishAsync<TMessage>(
        IServiceProvider services,
        IReadOnlyList<TMessage> messages,
        Func<TMessage, string> payloadId,
        int tenantId,
        string part,
        DateTimeOffset createdAt,
        CancellationToken cancellationToken,
        Func<TMessage, Guid>? traceId = null)
        where TMessage : notnull
    {
        OutboxMessageBatchItem<TMessage>[] items =
        [
            .. messages.Select(message => new OutboxMessageBatchItem<TMessage>(
                payloadId(message),
                message)
            {
                TraceId = traceId?.Invoke(message) ?? Guid.Empty,
            }),
        ];

        var clock = (FixedTimeProvider)services.GetRequiredService<TimeProvider>();
        var original = clock.Now;
        ulong published;
        try
        {
            clock.Now = createdAt;
            published = await services.GetRequiredService<IOutboxBulkWriter>().InsertBulk(
                new OutboxMessageBatch<TMessage>(items, new OutboxWriteTarget(tenantId, part)), null, cancellationToken);
        }
        finally
        {
            clock.Now = original;
        }

        if (published != (ulong)items.Length)
        {
            throw new InvalidOperationException(
                $"Expected to publish {items.Length} messages, published {published}.");
        }
    }
}

internal sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;

    public override DateTimeOffset GetUtcNow() => Now;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => Now.UtcTicks;
}
