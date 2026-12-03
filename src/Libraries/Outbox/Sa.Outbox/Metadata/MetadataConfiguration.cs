namespace Sa.Outbox.Metadata;

internal sealed class MetadataConfiguration : IOutboxMessageMetadataBuilder, IOutboxMessageMetadataProvider
{
    private readonly Dictionary<Type, OutboxMessageMetadata> _metadata = [];


    public IOutboxMessageMetadataBuilder AddMetadata<T>(string partName, Func<T, string>? getPayloadId = null)
        => Register(partName, getPayloadId, getTraceId: null);


    public IOutboxMessageMetadataBuilder AddMetadataWithTraceId<T>(
        string partName,
        Func<T, string>? getPayloadId = null,
        Func<T, Guid>? getTraceId = null)
        => Register(partName, getPayloadId, getTraceId);


    private MetadataConfiguration Register<T>(
        string partName,
        Func<T, string>? getPayloadId,
        Func<T, Guid>? getTraceId)
    {
        if (string.IsNullOrWhiteSpace(partName))
        {
            throw new ArgumentException(
                "Part name cannot be null or whitespace",
                nameof(partName));
        }

        // Keep the typed delegates: wrapping them in Func<object, ...> boxed a value T on every
        // publish. A null means "use the IOutboxPublishable fallback", which the metadata resolves
        // here, once, instead of on every publish: the dictionary key is typeof(T), so a lookup
        // can only return an instance of this exact closed type.
        _metadata[typeof(T)] = new OutboxMessageMetadata<T>(partName, getPayloadId, getTraceId);

        return this;
    }


    public OutboxMessageMetadata GetMetadata(Type messageType)
    {
        if (_metadata.TryGetValue(messageType, out var metadata))
        {
            return metadata;
        }

        return OutboxMessageMetadata.Empty;
    }


    /// <summary>
    /// The shipped provider resolves the typed view without the interface default: only
    /// <see cref="Register{T}"/> writes this dictionary and it always stores the closed generic
    /// instance, so the cast cannot fail here.
    /// </summary>
    public OutboxMessageMetadata<TMessage> GetMetadata<TMessage>()
    {
        if (_metadata.TryGetValue(typeof(TMessage), out var metadata))
        {
            return (OutboxMessageMetadata<TMessage>)metadata;
        }

        return OutboxMessageMetadata<TMessage>.Unregistered;
    }


    internal void MergeFrom(MetadataConfiguration other)
    {
        foreach (var cmeta in other._metadata)
        {
            _metadata[cmeta.Key] = cmeta.Value;
        }
    }
}
