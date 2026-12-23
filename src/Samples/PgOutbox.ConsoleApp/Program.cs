using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PgOutbox;
using Sa.Outbox;
using Sa.Outbox.Delivery;
using Sa.Outbox.PostgreSql;
using Sa.Outbox.PostgreSql.Configuration;
using Sa.Outbox.Publication;
using Sa.Outbox.Serialization;
using System.Text.Json;
using System.Text.Json.Serialization;

Console.WriteLine("Hello, Pg Outbox!");

#pragma warning disable S2068
var connectionString = "Host=localhost;Username=postgres;Password=postgres;Database=postgres";
#pragma warning restore S2068

// default configure...
IHost host = Host.CreateDefaultBuilder().ConfigureServices(services => services
    // outbox
    .AddSaOutbox(builder => builder
        .WithTenants((_, t) => t.WithTenantIds(1, 2, 3))
        .WithMetadata((_, b) => b.AddMetadata<SomeMessage>("some", getPayloadId: p => p.PayloadId))
        .WithDeliveries(b => b
            .AddBatchConsumer<Group1Consumer, SomeMessage>((_, builder) =>
            {
                builder.WithInterval(TimeSpan.FromSeconds(5))
                    .StartImmediately()
                    .WithSingleIteration();
            })
            .AddBatchConsumerSingleton<RndConsumer, SomeMessage>("rnd", (_, builder) =>
            {
                builder.WithInterval(TimeSpan.FromSeconds(25))
                    .WithSingleIteration()
                    .WithMaxDeliveryAttempts(2);
            })
        )
    )
    // outbox for pg
    .AddSaOutboxUsingPostgreSql(cfg => cfg
        .WithDataSource(ds => ds.Options(ob => ob.Configure(o => o.ConnectionString = connectionString)))
        .WithOutboxSettings((_, settings) =>
        {
            settings.TableSettings.WithSchema("test");
        })
        .WithMessageSerializer(OutboxMessageSerializer.Instance)
    )
    // publish as service
    .AddHostedService<MessagePublisherService>()
)
.Build();

// -- code publish

var publisher = host.Services.GetRequiredService<IOutboxMessagePublisher>();

await publisher.PublishBatchAsync([
    new SomeMessage("01", "Hi 1"),
    new SomeMessage("02", "Hi 2"),
    new SomeMessage("03", "Hi 3")
], tenantId: 1);


await host.RunAsync();


namespace PgOutbox
{
    public sealed record SomeMessage(string PayloadId, string Message);


    public sealed class Group1Consumer(ILogger<Group1Consumer> logger) : IBatchConsumer<SomeMessage>
    {
        public async ValueTask Consume(
            OutboxConsumerSettings settings,
            OutboxMessageFilter filter,
            ReadOnlyMemory<IOutboxContextOperations<SomeMessage>> messages,
            CancellationToken cancellationToken)
        {
            await Task.Delay(100, cancellationToken);
            Monitor.Log(logger, filter, messages.Span);
        }

        public ValueTask ConsumeAsync(OutboxConsumerSettings settings, OutboxMessageFilter filter, ReadOnlyMemory<IOutboxContextOperations<SomeMessage>> messages, CancellationToken cancellationToken) => throw new NotImplementedException();
    }

    public sealed class RndConsumer(ILogger<RndConsumer> logger) : IBatchConsumer<SomeMessage>
    {
        static int _counter;

        public async ValueTask Consume(
            OutboxConsumerSettings settings,
            OutboxMessageFilter filter,
            ReadOnlyMemory<IOutboxContextOperations<SomeMessage>> messages,
            CancellationToken cancellationToken)
        {
            await Task.Delay(500, cancellationToken);

            if (Interlocked.Increment(ref _counter) > 2)
            {
                // runtime settings update — create a new settings snapshot
                // (In practice this would go through IOutboxSettingsManager)
            }

            foreach (var msg in messages.Span)
            {
                Handle(msg);
            }

            Monitor.Log(logger, filter, messages.Span);
        }

        private static void Handle(IOutboxContextOperations<SomeMessage> msg)
        {
            switch (Random.Shared.Next(0, 6))
            {
                case 0:
                    msg.Aborted("skip");
                    break;
                case 1:
                    msg.Warn(new InvalidOperationException("No permanent error"));
                    break;
                case 2:
                    msg.Postpone(TimeSpan.FromMinutes(1));
                    break;
                case 3:
                    msg.Retry(TimeSpan.FromSeconds(30), "retry");
                    break;
                case 4:
                    msg.Fail(new InvalidOperationException("Permanent error"));
                    break;
                default:
                    msg.Ok();
                    break;
            }
        }

        public ValueTask ConsumeAsync(OutboxConsumerSettings settings, OutboxMessageFilter filter, ReadOnlyMemory<IOutboxContextOperations<SomeMessage>> messages, CancellationToken cancellationToken) => throw new NotImplementedException();
    }


    static class Monitor
    {
        public static void Log(
            ILogger logger,
            OutboxMessageFilter filter,
            ReadOnlySpan<IOutboxContextOperations<SomeMessage>> messages)
        {
            SampleLog.MonitorHeader(logger, filter.ConsumerGroupId, filter.TenantId);

            foreach (var msg in messages)
            {
                DateTimeOffset now = msg.GetUtcNow();
                if (logger.IsEnabled(LogLevel.Information))
                {
                    SampleLog.MonitorMessage(
                        logger, now, msg.DeliveryInfo.TaskId, msg.Payload, msg.DeliveryResult.Code);
                }
            }
        }
    }


    public class MessagePublisherService(IOutboxMessagePublisher publisher) : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            try
            {
                for (int i = 0; i < 100 && !stoppingToken.IsCancellationRequested; i++)
                {
                    var tenantId = Random.Shared.Next(1, 4);
                    await Task.Delay(TimeSpan.FromSeconds(tenantId), stoppingToken);

                    await publisher.PublishAsync(
                        new SomeMessage(
                            i.ToString(),
                            DateTime.Now.ToString()),
                        tenantId,
                        stoppingToken);
                }
            }
            catch (OperationCanceledException)
            {
                // ignore
            }
        }
    }


    #region forAOT
    public class OutboxMessageSerializer : IOutboxMessageSerializer
    {
        public T? Deserialize<T>(Stream stream)
        {
            return typeof(T) switch
            {
                Type t when t == typeof(SomeMessage) =>
                    (T?)(object?)JsonSerializer.Deserialize<SomeMessage>(
                        stream, SomeMessageJsonSerializerContext.Default.SomeMessage),

                _ => default
            };
        }

        public void Serialize<T>(Stream stream, T value)
        {
            if (typeof(T) == typeof(SomeMessage))
                JsonSerializer.Serialize(stream, value!, SomeMessageJsonSerializerContext.Default.SomeMessage);
        }

        public readonly static OutboxMessageSerializer Instance = new();
    }

    [JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
    [JsonSerializable(typeof(SomeMessage))]
    public partial class SomeMessageJsonSerializerContext : JsonSerializerContext
    {
    }
    #endregion
}

internal static partial class SampleLog
{
    [LoggerMessage(EventId = 1, Level = LogLevel.Warning, Message = "======= {Group} : {Tenant} =======")]
    public static partial void MonitorHeader(ILogger logger, string group, int tenant);

    [LoggerMessage(EventId = 2, Level = LogLevel.Information, Message = "{Date}   #{TaskId}: {Payload} [{Code}]")]
    public static partial void MonitorMessage(
        ILogger logger, DateTimeOffset date, long taskId, object payload, DeliveryStatusCode code);
}
