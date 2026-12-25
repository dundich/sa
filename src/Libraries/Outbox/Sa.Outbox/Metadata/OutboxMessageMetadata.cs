namespace Sa.Outbox.Metadata;


/// <summary>
/// Part routing shared by every message type, so a caller that only needs the part name (delivery
/// filters, snapshots) does not have to bind a payload type. The resolvers themselves live on the
/// generic <see cref="OutboxMessageMetadata{TMessage}"/>: a publish path binds one exact delegate
/// once, at registration, instead of testing a <see cref="Delegate"/> field on every message.
/// </summary>
internal abstract class OutboxMessageMetadata
{
    protected OutboxMessageMetadata(string partName) => PartName = partName;

    public string PartName { get; }

    /// <summary>
    /// Fallback for a message type that was never registered: part <c>"root"</c>. Publishing an
    /// unregistered type is supported, so the untyped fallback keeps <see cref="PartName"/> usable.
    /// </summary>
    public static OutboxMessageMetadata Empty { get; } = new Unregistered();

    private sealed class Unregistered() : OutboxMessageMetadata("root");
}


/// <summary>
/// Metadata for one closed message type. The explicit resolvers, or the
/// <see cref="IOutboxPublishable"/> defaults, are resolved once — in the constructor, at
/// registration — so the publish loop pays a single typed delegate call per message: no
/// <c>as</c> on a <see cref="Delegate"/> field, no type test and no null-coalescing branch there.
/// </summary>
internal sealed class OutboxMessageMetadata<TMessage> : OutboxMessageMetadata
{
    private readonly Func<TMessage, string> _getPayloadId;

    private readonly Func<TMessage, Guid> _getTraceId;

    public OutboxMessageMetadata(
        string partName,
        Func<TMessage, string>? getPayloadId = null,
        Func<TMessage, Guid>? getTraceId = null) : base(partName)
    {
        // The interface test is reflection, but it runs once per registration, not per message;
        // it is also the only correct way to call an interface member on an unconstrained type
        // parameter (`default(TMessage) is IOutboxPublishable` is false for every reference type).
        // A value type that implements the interface boxes on that call; registering an explicit
        // resolver avoids the box entirely.
        bool isPublishable = typeof(IOutboxPublishable).IsAssignableFrom(typeof(TMessage));

        _getPayloadId = getPayloadId
            ?? (isPublishable
                ? static message => ((IOutboxPublishable)(message ?? throw new ArgumentNullException(nameof(message)))).GetPayloadId()
                : static _ => string.Empty);

        _getTraceId = getTraceId
            ?? (isPublishable
                ? static message => ((IOutboxPublishable)(message ?? throw new ArgumentNullException(nameof(message)))).GetTraceId()
                : static _ => Guid.Empty);
    }

    public string GetPayloadId(TMessage message) => _getPayloadId(message);

    /// <summary>
    /// Resolves the message's trace id: the explicit resolver first, then the
    /// <see cref="IOutboxPublishable"/> default. <see cref="Guid.Empty"/> means "not supplied" and is
    /// resolved from the ambient W3C activity, then a generated UUID v7.
    /// </summary>
    public Guid GetTraceId(TMessage message) => _getTraceId(message);

    /// <summary>
    /// Typed counterpart of <see cref="OutboxMessageMetadata.Empty"/>, for a type that was never
    /// registered. Named differently on purpose: it would otherwise hide the base member.
    /// </summary>
    public static OutboxMessageMetadata<TMessage> Unregistered { get; } = new("root");
}
