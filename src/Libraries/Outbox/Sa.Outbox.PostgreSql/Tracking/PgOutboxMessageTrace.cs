using Sa.Outbox.Delivery;

namespace Sa.Outbox.PostgreSql.Tracking;

/// <summary>
/// One stored message and the state of each retained delivery task.
/// </summary>
/// <remarks>
/// A group creates a task when it loads the message. Each manual requeue creates a new task
/// linked to its source by <see cref="PgOutboxDeliveryState.ParentTaskId"/>.
/// Retention can remove older tasks independently of the message.
/// </remarks>
public sealed record PgOutboxMessageTrace
{
    /// <summary>
    /// The database-assigned insertion order (<c>msg_seq</c>). This is the order the
    /// provider delivers in, so it is also the right key to compare two messages by.
    /// </summary>
    public required long MsgSeq { get; init; }

    /// <summary>The caller-supplied payload id (<c>msg_payload_id</c>). Not unique.</summary>
    public required string PayloadId { get; init; }

    /// <summary>
    /// The message's trace id (<c>msg_trace_id</c>): the caller-supplied id or the v7 UUID the outbox
    /// generated at publish time. Not unique — messages published together inside one activity share
    /// it.
    /// </summary>
    /// <remarks>
    /// Not <c>required</c>: the member was added after the record shipped, and a constructor that
    /// does not set it stays source-compatible instead of failing to compile.
    /// </remarks>
    public Guid TraceId { get; init; }

    /// <summary>The tenant that owns the message.</summary>
    public required int TenantId { get; init; }

    /// <summary>The message part (the second half of the message-table partition key).</summary>
    public required string Part { get; init; }

    /// <summary>When the message was stored.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>One state per retained task, ordered by group id. A group can have multiple tasks after a requeue.</summary>
    public required IReadOnlyList<PgOutboxDeliveryState> Deliveries { get; init; }

    /// <summary>Whether at least one delivery task is visible for this message.</summary>
    public bool IsLoaded => Deliveries.Count > 0;

    /// <summary>
    /// The aggregate state of all retained tasks, including manual replays.
    /// </summary>
    /// <remarks>
    /// A failed task keeps the stage at <see cref="PgOutboxMessageStage.Failed"/> even after
    /// a successful replay, for as long as that failed task is visible.
    /// Use <see cref="GetMissingGroups"/> to find groups with no visible tasks.
    /// </remarks>
    public PgOutboxMessageStage Stage
    {
        get
        {
            if (Deliveries.Count == 0) return PgOutboxMessageStage.NotLoaded;

            bool inFlight = false;

            foreach (PgOutboxDeliveryState delivery in Deliveries)
            {
                if (delivery.StatusCode.IsError()) return PgOutboxMessageStage.Failed;

                if (!delivery.IsTerminal) inFlight = true;
            }

            return inFlight ? PgOutboxMessageStage.InFlight : PgOutboxMessageStage.Settled;
        }
    }

    /// <summary>
    /// Returns the expected groups that have no state for this message yet, preserving the order of
    /// <paramref name="expectedGroups"/>.
    /// </summary>
    /// <remarks>
    /// The provider cannot know which groups <em>should</em> receive a message: a group gets a task row
    /// only when its loader pulls the message, and the registered set lives in DI, not in the storage.
    /// Pass the groups you consider relevant (for example the registry from
    /// <see cref="IPgOutboxMessageTracker.GetConsumerGroupsAsync"/>) to tell "delivered to all of them"
    /// apart from "delivered to the only one that picked it up".
    /// </remarks>
    /// <param name="expectedGroups">The group ids to check for.</param>
    /// <returns>The ids without a state, in the order they were supplied.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="expectedGroups"/> is <see langword="null"/>.</exception>
    public IReadOnlyList<string> GetMissingGroups(IEnumerable<string> expectedGroups)
    {
        ArgumentNullException.ThrowIfNull(expectedGroups);

        HashSet<string> loaded = new(StringComparer.Ordinal);

        foreach (PgOutboxDeliveryState delivery in Deliveries)
        {
            _ = loaded.Add(delivery.ConsumerGroup);
        }

        List<string> missing = [];
        HashSet<string> seen = new(StringComparer.Ordinal);

        foreach (string group in expectedGroups)
        {
            if (string.IsNullOrWhiteSpace(group) || loaded.Contains(group) || !seen.Add(group))
                continue;

            missing.Add(group);
        }

        return missing;
    }
}
