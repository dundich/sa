namespace Sa.Outbox.PostgreSql.Tracking;

/// <summary>
/// The aggregate state of one message across all retained tasks.
/// </summary>
/// <remarks>
/// Original tasks and manual replays contribute independently. Use
/// <see cref="PgOutboxMessageTrace.GetMissingGroups"/> to find groups with no visible tasks.
/// </remarks>
public enum PgOutboxMessageStage
{
    /// <summary>Stored with no visible delivery tasks.</summary>
    NotLoaded = 0,

    /// <summary>At least one task is unfinished and none has failed permanently.</summary>
    InFlight = 1,

    /// <summary>
    /// At least one retained task failed permanently, even if a later replay succeeded.
    /// </summary>
    Failed = 2,

    /// <summary>All visible tasks reached a terminal outcome without an error.</summary>
    Settled = 3,
}
