namespace Sa.Outbox.Metadata;

/// <summary>
/// Builds metadata registrations for outbox message types, including part names and payload ID resolvers.
/// Metadata is used to route messages to the correct partitioned table and extract unique identifiers.
/// </summary>
public interface IOutboxMessageMetadataBuilder
{
    /// <summary>
    /// Registers metadata for a message type using an explicit part name and optional payload ID resolver.
    /// </summary>
    /// <typeparam name="TMessage">The message type to register metadata for.</typeparam>
    /// <param name="partName">The logical partition name associated with the message type (e.g., <c>"orders"</c>).</param>
    /// <param name="getPayloadId">An optional delegate to extract the unique payload identifier from a message.</param>
    /// <returns>The same <see cref="IOutboxMessageMetadataBuilder"/> instance for chaining.</returns>
    IOutboxMessageMetadataBuilder AddMetadata<TMessage>(
        string partName,
        Func<TMessage, string>? getPayloadId = null);

    /// <summary>
    /// Registers metadata for a message type with an explicit payload ID resolver and a trace ID
    /// resolver.
    /// </summary>
    /// <remarks>
    /// The trace id is per message. Return <see cref="Guid.Empty"/> from
    /// <paramref name="getTraceId"/> — or pass <see langword="null"/> — to let the outbox generate a
    /// v7 id at publish time. The generated id is not returned by <c>Publish</c>, so a caller that
    /// wants to look the message up later must supply its own id.
    /// </remarks>
    /// <typeparam name="TMessage">The message type to register metadata for.</typeparam>
    /// <param name="partName">The logical partition name associated with the message type (e.g., <c>"orders"</c>).</param>
    /// <param name="getPayloadId">An optional delegate to extract the unique payload identifier from a message.</param>
    /// <param name="getTraceId">An optional delegate to extract the caller-supplied trace id from a message.</param>
    /// <returns>The same <see cref="IOutboxMessageMetadataBuilder"/> instance for chaining.</returns>
    /// <exception cref="NotSupportedException">
    /// The implementation does not override this method and therefore cannot store the trace id
    /// resolver. Silently ignoring it would make <c>GetByTraceIdAsync</c> miss a message the caller
    /// believed it had tagged, so the default fails at registration instead.
    /// </exception>
    IOutboxMessageMetadataBuilder AddMetadataWithTraceId<TMessage>(
        string partName,
        Func<TMessage, string>? getPayloadId = null,
        Func<TMessage, Guid>? getTraceId = null)
    {
        // A third-party builder written before this member existed still compiles, but it has no
        // way to store a per-message trace resolver. Ignoring getTraceId would silently drop the
        // caller's tag, so fail loudly; the built-in builder overrides this method.
        throw new NotSupportedException(
            $"{GetType().FullName} does not support trace id resolvers. Override "
            + "AddMetadataWithTraceId, or register the message with AddMetadata and supply the trace "
            + "id from the message itself (IOutboxPublishable.GetTraceId).");
    }

    /// <summary>
    /// Registers metadata for a message type that implements <see cref="IOutboxPublishable"/>,
    /// automatically deriving the part name and payload ID resolver from the type itself.
    /// </summary>
    /// <typeparam name="TMessage">A message type implementing <see cref="IOutboxPublishable"/>.</typeparam>
    /// <returns>The same <see cref="IOutboxMessageMetadataBuilder"/> instance for chaining.</returns>
    IOutboxMessageMetadataBuilder AddMetadata<TMessage>() where TMessage : IOutboxPublishable
    {
        return AddMetadata<TMessage>(TMessage.PartName, m => m.GetPayloadId());
    }
}
