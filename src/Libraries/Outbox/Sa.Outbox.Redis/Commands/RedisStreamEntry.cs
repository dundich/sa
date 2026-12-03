using StackExchange.Redis;

namespace Sa.Outbox.Redis.Commands;

/// <summary>
/// Field readers shared by the two places that build a domain object from a stream entry: rent
/// (<c>RentDeliveryCommand</c>) and the poison handler (<c>RedisOutboxPoisonMessageFactory</c>).
/// </summary>
internal static class RedisStreamEntry
{
    /// <summary>
    /// Reads <see cref="RedisOutboxFields.TraceId"/>. An entry written before the field existed has
    /// none, and only that case yields <see cref="Guid.Empty"/> — the core publisher always stamps a
    /// non-empty id, so an empty value here means "stored by an older version".
    /// </summary>
    public static Guid GetTraceId(StreamEntry entry)
        => Guid.TryParse((string?)entry[RedisOutboxFields.TraceId], out Guid parsed)
            ? parsed
            : Guid.Empty;
}
