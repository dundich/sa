namespace Sa.Outbox;

/// <summary>
/// Marks a message type as publishable through the Outbox pattern.
/// Implementors supply a unique payload identifier, the owning tenant ID, and the logical partition name used for routing.
/// </summary>
public interface IOutboxPublishable
{
    /// <summary>
    /// Gets or produces a unique identifier for the message payload.
    /// Used by the Outbox infrastructure to track delivery attempts and prevent duplicates.
    /// </summary>
    string GetPayloadId();

    /// <summary>
    /// Gets the caller-supplied trace identifier of this message.
    /// The trace id is stored next to the payload and can be used to look the message up later
    /// (for PostgreSQL, see <c>IPgOutboxMessageTracker.GetByTraceIdAsync</c>).
    /// </summary>
    /// <remarks>
    /// Unlike <see cref="GetPayloadId"/> this value is a <see cref="Guid"/> and is expected to be unique
    /// per message. Return <see cref="Guid.Empty"/> (the default) to let the outbox stamp one from the
    /// message's publish timestamp; that generated id is not returned by <c>Publish</c>, so a caller
    /// that needs to look the message up must supply its own id.
    /// </remarks>
    Guid GetTraceId() => Guid.Empty;

    /// <summary>
    /// Gets the tenant identifier that owns this message type.
    /// </summary>
    int GetTenantId();
    /// <summary>
    /// Gets the logical identifier of the partition associated with this type.
    /// Used for routing messages to specific tables, shards, or storage groups (e.g., <c>outbox_orders</c>, <c>outbox_eu</c>).
    /// </summary>
    /// <example>"orders", "notifications", "us_west"</example>
    static abstract string PartName { get; }
}
