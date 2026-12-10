namespace Sa.Outbox.PostgreSql.Configuration;

/// <summary>
/// Settings of the two storage-backed gauges, <c>outbox.backlog.messages</c> and
/// <c>outbox.delivery.age</c> — and of nothing else.
/// </summary>
/// <remarks>
/// <para>
/// The gauges are fed by <c>IOutboxBacklogProbe</c>, which the metrics loop calls at most once every
/// 30 seconds — and only while a meter listener is subscribed to the outbox meter. The probe runs one
/// read-only statement per consumer group, aggregated over every tenant of this provider, so its cost
/// grows with the tenant count and with the age of the oldest undelivered task.
/// </para>
/// <para>
/// This object exists for the one deployment knob that trade-off needs. It never changes delivery:
/// what the delivery loop rents is decided by each group's own <c>LookbackInterval</c> and
/// <c>BatchingWindow</c>, and retention by
/// <see cref="PgOutboxCleanupSettings.DropPartsAfterRetention"/>.
/// </para>
/// </remarks>
public sealed class PgOutboxBacklogSettings
{
    /// <summary>
    /// Gets or sets how old a task may be and still count as backlog.
    /// <see langword="null"/> — the default — applies no limit, so a group's own
    /// <c>LookbackInterval</c> is the only bound and every undelivered task is counted.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Where it applies:</b> as the lower bound of the probe's single statement
    /// (<c>msg_created_at</c> and <c>task_created_at</c>), for every consumer group of this provider.
    /// The effective bound is the later of the group's lookback and <c>now - MaxTaskAge</c>, so the
    /// option can only shorten the measured window, never extend it. Two consequences follow: a task
    /// older than this is not counted, and <c>outbox.delivery.age</c> can never exceed it — a queue
    /// holding only stale work reads as empty.
    /// </para>
    /// <para>
    /// <b>What it does not touch:</b> delivery (a group still rents by its own
    /// <c>LookbackInterval</c> and <c>BatchingWindow</c>), the tracking queries, retention/cleanup, the
    /// publish path — and it has no effect at all while nothing subscribes to the meter, because the
    /// gauges and their query only exist for a listener.
    /// </para>
    /// <para>
    /// <b>When it is read:</b> once, when the provider's services are first resolved (the probe is a
    /// keyed singleton). Set it from <c>WithOutboxSettings</c> at registration time; a value changed on
    /// an already resolved <see cref="PgOutboxSettings"/> is not observed. A value that is not positive
    /// fails startup validation instead of silently producing an empty gauge.
    /// </para>
    /// </remarks>
    /// <example>
    /// <code>
    /// services.AddSaOutboxUsingPostgreSql(pg => pg
    ///     .WithOutboxSettings((_, settings) =>
    ///         settings.BacklogSettings.MaxTaskAge = TimeSpan.FromHours(6)));
    /// </code>
    /// </example>
    public TimeSpan? MaxTaskAge { get; set; }

    /// <summary>Fails a non-positive limit at startup instead of silently producing an empty gauge.</summary>
    internal void Validate()
    {
        if (MaxTaskAge is { } maxTaskAge && maxTaskAge <= TimeSpan.Zero)
        {
            throw new ArgumentException(
                "The backlog task age must be positive. Leave it null to read the full lookback of " +
                "each consumer group.",
                nameof(MaxTaskAge));
        }
    }
}
