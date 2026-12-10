using Sa.Outbox.Delivery;

namespace Sa.Outbox.Telemetry;

/// <summary>The bounded set of delivery outcomes the <c>outbox.deliver.messages</c> counter reports.</summary>
/// <remarks>
/// Every <see cref="DeliveryStatusCode"/> folds into one of these six values, so the counter's tag
/// cardinality cannot grow with the status range or with a consumer's error text.
/// </remarks>
internal enum DeliveryOutcome
{
    /// <summary>2xx: the consumer accepted the message.</summary>
    Ok = 0,

    /// <summary>
    /// 299: the consumer deliberately gave up on the message (user or system intervention). A terminal
    /// success in the status model, but it is reported on its own — an abort is not an acceptance, and
    /// hiding it inside <see cref="Ok"/> would remove the only metric that shows it.
    /// </summary>
    Aborted = 1,

    /// <summary>103: the consumer deferred the message without burning an attempt.</summary>
    Postponed = 2,

    /// <summary>104 and 4xx: the message will be rented again.</summary>
    Retry = 3,

    /// <summary>5xx, including 508: the message is terminal.</summary>
    Dead = 4,

    /// <summary>301 and anything outside the known ranges: terminal without a consumer decision.</summary>
    Skipped = 5,
}

/// <summary>
/// Per-outcome tallies of one delivered batch, computed before the statuses are persisted.
/// </summary>
/// <remarks>
/// A struct (not a <c>Span</c>) because it has to survive the <c>await</c> that writes the statuses:
/// the counter is only incremented after <c>ReturnDelivery</c> succeeded, so a failed write is not
/// reported as a delivery.
/// </remarks>
internal struct DeliveryOutcomeCounts
{
    /// <summary>
    /// Every outcome once, in enum order: what <see cref="OutboxMetrics.RecordDelivery"/> iterates.
    /// Derived rather than a hand-written count, so a new <see cref="DeliveryOutcome"/> cannot be
    /// silently missing from the counter.
    /// </summary>
    public static readonly DeliveryOutcome[] Outcomes = Enum.GetValues<DeliveryOutcome>();

    /// <summary>Number of accepted messages.</summary>
    public int Ok;

    /// <summary>Number of messages the consumer aborted.</summary>
    public int Aborted;

    /// <summary>Number of postponed messages.</summary>
    public int Postponed;

    /// <summary>Number of messages scheduled for another attempt.</summary>
    public int Retry;

    /// <summary>Number of messages that reached a terminal failure.</summary>
    public int Dead;

    /// <summary>Number of messages that were moved away or skipped.</summary>
    public int Skipped;

    /// <summary>Tallies the statuses of a delivered batch.</summary>
    /// <typeparam name="TMessage">The message type of the batch.</typeparam>
    /// <param name="messages">The batch, after the post-handle policy has finalised every status.</param>
    /// <returns>The counts of the batch.</returns>
    public static DeliveryOutcomeCounts For<TMessage>(
        ReadOnlySpan<IOutboxContextOperations<TMessage>> messages)
    {
        DeliveryOutcomeCounts counts = default;

        foreach (IOutboxContextOperations<TMessage> message in messages)
        {
            counts.Add(message.DeliveryResult.Code);
        }

        return counts;
    }

    /// <summary>Folds one status into the matching bucket.</summary>
    /// <param name="code">The final status of one delivery.</param>
    public void Add(DeliveryStatusCode code)
    {
        switch (Classify(code))
        {
            case DeliveryOutcome.Ok:
                Ok++;
                break;
            case DeliveryOutcome.Aborted:
                Aborted++;
                break;
            case DeliveryOutcome.Postponed:
                Postponed++;
                break;
            case DeliveryOutcome.Retry:
                Retry++;
                break;
            case DeliveryOutcome.Dead:
                Dead++;
                break;
            case DeliveryOutcome.Skipped:
                Skipped++;
                break;
        }
    }

    /// <summary>Returns the tally of one outcome.</summary>
    /// <param name="outcome">The bucket to read.</param>
    /// <returns>How many messages of the batch fell into that bucket.</returns>
    public readonly int this[DeliveryOutcome outcome] => outcome switch
    {
        DeliveryOutcome.Ok => Ok,
        DeliveryOutcome.Aborted => Aborted,
        DeliveryOutcome.Postponed => Postponed,
        DeliveryOutcome.Retry => Retry,
        DeliveryOutcome.Dead => Dead,
        _ => Skipped,
    };

    /// <summary>Maps an HTTP-like delivery status onto the metric's outcome tag.</summary>
    /// <param name="code">The final status of one delivery.</param>
    /// <returns>The bounded outcome the status belongs to.</returns>
    public static DeliveryOutcome Classify(DeliveryStatusCode code)
    {
        // Before IsSuccess(): 299 is inside its 200..299 range, but "the consumer aborted" is not an
        // acceptance, and the counter would otherwise have no way to show it.
        if (code == DeliveryStatusCode.Aborted) return DeliveryOutcome.Aborted;
        if (code.IsSuccess()) return DeliveryOutcome.Ok;
        if (code == DeliveryStatusCode.Postpone) return DeliveryOutcome.Postponed;
        if (code == DeliveryStatusCode.Retry || code.IsWarning()) return DeliveryOutcome.Retry;
        if (code.IsError()) return DeliveryOutcome.Dead;

        // 301 MovedPermanently is terminal but outside every range above; so are the storage-side
        // Pending/Processing states, which a delivered batch can never carry.
        return DeliveryOutcome.Skipped;
    }

    /// <summary>The value reported under the <c>outbox.outcome</c> tag.</summary>
    /// <param name="outcome">The bucket to name.</param>
    /// <returns>A short, stable string — never localized and never derived from an exception.</returns>
    public static string Tag(DeliveryOutcome outcome) => outcome switch
    {
        DeliveryOutcome.Ok => "ok",
        DeliveryOutcome.Aborted => "aborted",
        DeliveryOutcome.Postponed => "postponed",
        DeliveryOutcome.Retry => "retry",
        DeliveryOutcome.Dead => "dead",
        _ => "skipped",
    };
}
