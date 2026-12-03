namespace Sa.Outbox.Metadata;

internal interface IOutboxMessageMetadataProvider
{
    OutboxMessageMetadata GetMetadata(Type messageType);

    /// <summary>
    /// The typed view for one message type: one cast per publish call, not per message. A provider
    /// that does not know the type (or a test double that only implements the untyped member)
    /// returns <see cref="OutboxMessageMetadata.Empty"/>, which is replaced with the typed
    /// fallback rather than thrown from the publish path.
    /// </summary>
    OutboxMessageMetadata<TMessage> GetMetadata<TMessage>()
        => GetMetadata(typeof(TMessage)) as OutboxMessageMetadata<TMessage>
           ?? OutboxMessageMetadata<TMessage>.Unregistered;
}
