using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Sa.Outbox.Redis.Poison;

/// <summary>
/// The default <see cref="IRedisOutboxPoisonHandler"/>: logs a warning and lets the provider
/// acknowledge the entry.
/// </summary>
/// <remarks>
/// Nothing is persisted by the provider. The stream entry itself stays in the message stream until
/// retention trims it, so its payload can still be inspected with <c>XRANGE</c>; replace this
/// handler to keep the message somewhere durable or to raise an alert.
/// </remarks>
internal sealed partial class DropPoisonHandler(ILogger<DropPoisonHandler>? logger = null)
    : IRedisOutboxPoisonHandler
{
    private readonly ILogger _logger = logger ?? NullLogger<DropPoisonHandler>.Instance;

    public ValueTask HandleAsync(RedisOutboxPoisonMessage message, CancellationToken cancellationToken)
    {
        LogDropped(
            _logger,
            message.PayloadType,
            message.PayloadId,
            message.TraceId,
            message.ConsumerGroup,
            message.TenantId,
            message.Part,
            message.Attempt,
            (int)message.StatusCode,
            message.StatusMessage,
            message.Exception);

        return ValueTask.CompletedTask;
    }

    // The parameter list is dictated by the message template: one argument per structured field
    // plus the logger and the exception overload. Shortening it would drop fields an operator needs
    // to locate the message (payload, trace, group, tenant, part, attempt, status) — and a
    // source-generated logger method cannot take a bundle instead. This is the one documented
    // S107 exception in the libraries.
#pragma warning disable S107 // Methods should not have too many parameters
    [LoggerMessage(
        EventId = 8201,
        Level = LogLevel.Warning,
        Message = "Redis Outbox dropped poison message {PayloadType}/{PayloadId} (trace {TraceId}, group '{ConsumerGroup}', tenant {TenantId}, part '{Part}', attempt {Attempt}, status {StatusCode}): {StatusMessage}")]
    static partial void LogDropped(
        ILogger logger,
        string payloadType,
        string payloadId,
        Guid traceId,
        string consumerGroup,
        int tenantId,
        string part,
        int attempt,
        int statusCode,
        string statusMessage,
        Exception? exception);
#pragma warning restore S107 // Methods should not have too many parameters
}
