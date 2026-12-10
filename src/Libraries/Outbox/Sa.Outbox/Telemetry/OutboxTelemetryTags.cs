namespace Sa.Outbox.Telemetry;

/// <summary>
/// Attribute names used by the outbox activities. The <c>messaging.*</c> keys follow the
/// OpenTelemetry semantic conventions; the <c>outbox.*</c> keys are the library's own additions.
/// </summary>
internal static class OutboxTelemetryTags
{
    internal const string SystemValue = "sa.outbox";

    internal const string MessagingSystem = "messaging.system";
    internal const string MessagingOperation = "messaging.operation";
    internal const string MessagingBatchMessageCount = "messaging.batch.message_count";
    internal const string MessagingMessageId = "messaging.message.id";
    internal const string MessagingMessageType = "messaging.message.type";

    internal const string OutboxPart = "outbox.part";
    internal const string OutboxProvider = "outbox.provider";
    internal const string OutboxTenantId = "outbox.tenant_id";
    internal const string OutboxTraceId = "outbox.trace_id";
    internal const string OutboxAttempt = "outbox.attempt";
    internal const string OutboxOperation = "outbox.operation";
    internal const string OutboxConsumerGroup = "outbox.consumer_group";
    internal const string OutboxOutcome = "outbox.outcome";

    internal const string PublishOperation = "publish";
    internal const string InsertOperation = "insert";
}
