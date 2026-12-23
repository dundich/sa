namespace Sa.Outbox.Metadata;

/// <summary>
/// Builds metadata registrations for outbox message types, including part names and payload ID resolvers.
/// Metadata is used to route messages to the correct partitioned table and extract unique identifiers.
/// </summary>
public interface IOutboxMessageMetadataBuilder
{
    /// <summary>Registers routing and optional payload and trace id resolvers.</summary>
    IOutboxMessageMetadataBuilder AddMetadata<TMessage>(
        string partName,
        Func<TMessage, string>? getPayloadId = null,
        Func<TMessage, Guid>? getTraceId = null);

    /// <summary>
    /// Registers metadata for a message type that implements <see cref="IOutboxPublishable"/>,
    /// automatically deriving the part name and payload ID resolver from the type itself.
    /// </summary>
    /// <typeparam name="TMessage">A message type implementing <see cref="IOutboxPublishable"/>.</typeparam>
    /// <returns>The same <see cref="IOutboxMessageMetadataBuilder"/> instance for chaining.</returns>
    IOutboxMessageMetadataBuilder AddMetadata<TMessage>() where TMessage : IOutboxPublishable
    {
        return AddMetadata<TMessage>(TMessage.PartName, static m => m.GetPayloadId(), static m => m.GetTraceId());
    }
}
