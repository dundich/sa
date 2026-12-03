namespace Sa.Outbox.Exceptions;

/// <summary>
/// One message of a failed publish chunk: the caller-supplied payload id and the trace id the
/// outbox assigned to it. The payload itself is not retained by the exception.
/// </summary>
/// <param name="PayloadId">The payload id (<c>msg_payload_id</c>) of the message.</param>
/// <param name="TraceId">The per-message trace id (<c>msg_trace_id</c>) of the message.</param>
public readonly record struct OutboxPublishItem(string PayloadId, Guid TraceId);

/// <summary>
/// Raised when a storage write of a publish chunk fails. Unlike a plain
/// <see cref="OutboxException"/>, it carries the messages of the failed chunk and the trace ids they
/// were given, so a caller can retry those messages; when the caller supplied the id, the retry
/// keeps the same trace id.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Sent"/> and <see cref="Items"/> are best effort, not an exact ledger. A chunk is
/// atomic only where the provider makes it so (one transaction per chunk in PostgreSQL, the
/// in-memory store). A provider that writes entries and then does bookkeeping — Redis appends the
/// stream entries before updating its tenant set and trimmer — can fail after some or all of
/// <see cref="Items"/> are already stored. In that case <see cref="Sent"/> under-reports and a retry
/// of <see cref="Items"/> can duplicate messages: the outbox is at-least-once, so a retry must be
/// idempotent. A PostgreSQL <c>COMMIT</c> that fails in an ambiguous way is the same situation.
/// </para>
/// <para>
/// Publishing inside a caller-supplied transaction changes what <see cref="Sent"/> means: the
/// earlier chunks of the same call were accepted, but nothing is committed until that transaction
/// commits — the caller rolls them back with it. Treat <see cref="Sent"/> as "accepted before the
/// failing chunk", not as "visible in the database".
/// </para>
/// <para>
/// A retry keeps the trace id only for a caller-supplied id. An id the outbox generated is reported
/// in <see cref="Items"/> for correlation and idempotency; it cannot be fed back through
/// <c>Publish</c>, which returns the message count rather than the generated ids.
/// </para>
/// <para>
/// Cancellation is never wrapped: an <see cref="OperationCanceledException"/> reaches the caller
/// unchanged, per the outbox cancellation contract. Argument and programming errors
/// (<see cref="ArgumentException"/>, <see cref="NotSupportedException"/>) also pass through
/// unwrapped, so a wrong publish context is not reported as a storage failure. Every other
/// exception — including an unexpected provider failure — is treated as a storage failure and
/// wrapped, so that the failing chunk is never lost.
/// </para>
/// </remarks>
public sealed class OutboxPublishException : OutboxException
{
    /// <summary>
    /// The array backing <see cref="Items"/>. Kept so <see cref="WithAcceptedBefore"/> hands the
    /// widened copy the same read-only content instead of copying it again.
    /// </summary>
    private readonly OutboxPublishItem[] _items;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="message">The error message.</param>
    /// <param name="sent">How many messages were accepted before the failing chunk.</param>
    /// <param name="items">The messages of the chunk that failed.</param>
    /// <param name="innerException">The provider failure.</param>
    public OutboxPublishException(
        string message,
        ulong sent,
        IReadOnlyList<OutboxPublishItem> items,
        Exception? innerException)
        : this(message, sent, CopyItems(items), innerException)
    {
    }

    /// <summary>
    /// Initializes a new instance that takes ownership of <paramref name="items"/>. The publisher
    /// allocates that array exclusively for the exception, so no second copy is needed; it must be
    /// treated as read-only content afterwards (<see cref="WithAcceptedBefore"/> shares it).
    /// </summary>
    internal OutboxPublishException(
        string message,
        ulong sent,
        OutboxPublishItem[] items,
        Exception? innerException)
        : base(message, innerException)
    {
        Sent = sent;
        _items = items;
        Items = Array.AsReadOnly(items);
    }

    /// <summary>How many messages were accepted before the failing chunk.</summary>
    /// <remarks>
    /// Outside a caller-supplied transaction this is the number already committed. Inside one it is
    /// the number accepted so far: those messages are still uncommitted and are rolled back with
    /// the caller's transaction.
    /// </remarks>
    public ulong Sent { get; }

    /// <summary>The messages of the chunk that failed, in publish order.</summary>
    /// <remarks>
    /// A retry can keep the trace id only when the caller supplied it. For an id the outbox
    /// generated, <see cref="OutboxPublishItem.TraceId"/> is for correlation and idempotency —
    /// <c>Publish</c> does not accept it back.
    /// </remarks>
    public IReadOnlyList<OutboxPublishItem> Items { get; }

    /// <summary>
    /// The same failure with <see cref="Sent"/> widened by the messages accepted before the failing
    /// chunk in an earlier part of the same call. Used by the tenant-grouping overloads of
    /// <c>IOutboxMessagePublisher</c>, which publish one tenant at a time and would otherwise report
    /// only the count of the last group.
    /// </summary>
    /// <remarks>
    /// The widened copy shares <see cref="Items"/> with this instance — the backing array is never
    /// mutated — but it is a new exception object, so its own stack names the rethrow site while the
    /// provider's original failure stays in <see cref="Exception.InnerException"/>.
    /// </remarks>
    internal OutboxPublishException WithAcceptedBefore(ulong sent)
        => new(Describe(_items.Length, sent), sent, _items, InnerException);

    /// <summary>The error message of the failing chunk. Shared with the publisher's throw path.</summary>
    internal static string Describe(int failedCount, ulong sent)
        => $"The outbox failed to publish a batch of {failedCount} message(s) after {sent} "
            + "message(s) had already been accepted. The failed messages are available in Items.";

    private static OutboxPublishItem[] CopyItems(IReadOnlyList<OutboxPublishItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);

        // Copy: the caller's list (often the publisher's pooled buffer window) must not be able to
        // change what the exception reports after it has been thrown.
        var copy = new OutboxPublishItem[items.Count];
        for (int i = 0; i < copy.Length; i++)
        {
            copy[i] = items[i];
        }

        return copy;
    }
}
