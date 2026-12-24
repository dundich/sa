namespace Sa.Outbox.PlugServices;

/// <summary>
/// One message inside an <see cref="OutboxMessageBatch{TMessage}"/>: the payload and its
/// caller-supplied identifier. A struct rather than the <c>OutboxMessage&lt;TMessage&gt;</c>
/// record, so a bulk publish does not allocate one wrapper object per message.
/// </summary>
/// <typeparam name="TMessage">The type of the payload.</typeparam>
public readonly record struct OutboxMessageBatchItem<TMessage>(
    string PayloadId,
    TMessage Payload)
{
    /// <summary>
    /// The trace identifier of this message. The publisher fills it from the message metadata, or
    /// generates a v7 <see cref="Guid"/> when none was supplied, so providers never see an empty id.
    /// A property rather than a third positional parameter keeps the existing constructor source
    /// compatible for custom providers.
    /// </summary>
    public Guid TraceId { get; init; }

    /// <summary>Publishing span in W3C byte order as a signed 64-bit bit pattern. Zero means absent.</summary>
    public long ParentSpanId { get; init; }

    /// <summary>W3C flags of the publishing span, including the sampled bit.</summary>
    public byte TraceFlags { get; init; }
}

/// <summary>
/// A publish batch with one shared <see cref="PartInfo"/>. Every message of a publish call has
/// the same tenant and part, so the part is stored once for the batch instead of being
/// repeated on every message wrapper.
/// </summary>
/// <typeparam name="TMessage">The type of the payload.</typeparam>
public readonly struct OutboxMessageBatch<TMessage>
{
    /// <summary>Creates a batch over the given messages and shared part info.</summary>
    /// <param name="messages">The messages of the batch, in publish order.</param>
    /// <param name="partInfo">Destination shared by the batch. The writer assigns publication time.</param>
    public OutboxMessageBatch(
        ReadOnlyMemory<OutboxMessageBatchItem<TMessage>> messages,
        OutboxWriteTarget partInfo)
    {
        Messages = messages;
        PartInfo = partInfo;
    }

    /// <summary>The messages of this batch, in publish order.</summary>
    public ReadOnlyMemory<OutboxMessageBatchItem<TMessage>> Messages { get; }

    /// <summary>The part shared by every message of this batch.</summary>
    public OutboxWriteTarget PartInfo { get; }

    /// <summary>Number of messages in the batch.</summary>
    public int Count => Messages.Length;

    /// <summary>Whether the batch carries no messages.</summary>
    public bool IsEmpty => Messages.IsEmpty;
}
