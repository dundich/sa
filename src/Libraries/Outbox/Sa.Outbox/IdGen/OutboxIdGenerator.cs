namespace Sa.Outbox.IdGen;

/// <summary>
/// Default <see cref="IOutboxIdGenerator"/>: a UUID v7, whose first 48 bits are the message
/// timestamp, so ids sort by creation time.
/// </summary>
internal sealed class OutboxIdGenerator : IOutboxIdGenerator
{
    public Guid GenId(DateTimeOffset timestamp) => Guid.CreateVersion7(timestamp);
}
