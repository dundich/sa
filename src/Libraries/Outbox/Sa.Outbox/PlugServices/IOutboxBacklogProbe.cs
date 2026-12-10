namespace Sa.Outbox.PlugServices;

/// <summary>
/// One consumer group the backlog gauges are measured for, with the window the delivery loop rents by.
/// </summary>
/// <remarks>
/// The two intervals are the group's <see cref="Sa.Outbox.Delivery.OutboxConsumerSettings"/> values,
/// not defaults: a probe that applied its own seven-day lookback would report work the group will
/// never rent (a task older than the group's lookback stays in the table until retention drops its
/// partition) as a backlog that never drains.
/// </remarks>
/// <param name="ConsumerGroup">The consumer group id the entry belongs to.</param>
/// <param name="LookbackInterval">How far back the group still rents, from the start of the day.</param>
/// <param name="BatchingWindow">The delay a task waits out before it becomes rentable again.</param>
public sealed record OutboxBacklogTarget(
    string ConsumerGroup,
    TimeSpan LookbackInterval,
    TimeSpan BatchingWindow);

/// <summary>
/// How much work of one consumer group is ready to deliver right now.
/// </summary>
/// <param name="ConsumerGroup">The consumer group id the entry belongs to.</param>
/// <param name="ReadyCount">
/// Tasks the delivery loop would rent on its next poll: a rent-eligible status whose lease has
/// expired. Terminal outcomes (2xx, <c>MovedPermanently</c>, 5xx, <c>MaximumAttemptsError</c>) are
/// not counted — a dead letter is not backlog.
/// </param>
/// <param name="OldestAge">
/// Age of the oldest counted task, measured from the message's creation. <see cref="TimeSpan.Zero"/>
/// when <paramref name="ReadyCount"/> is zero.
/// </param>
public sealed record OutboxBacklogEntry(
    string ConsumerGroup,
    long ReadyCount,
    TimeSpan OldestAge);

/// <summary>
/// An optional, provider-owned view of the delivery backlog, used by the outbox backlog gauges.
/// </summary>
/// <remarks>
/// <para>
/// Registered keyed by provider key (the outbox scope key), next to
/// <see cref="IOutboxProviderHealth"/>. A provider that does not implement it publishes no backlog
/// gauges at all — the instruments are absent, not zero, so "this provider cannot tell" is not
/// mistaken for "the queue is empty".
/// </para>
/// <para>
/// The probe is called from the metrics refresh loop, not from the delivery path: keep it cheap,
/// bound it to the requested targets, and never let it write. The outbox calls it at most once per
/// refresh interval (30 seconds) and reuses the cached answer for every scrape in between.
/// </para>
/// </remarks>
public interface IOutboxBacklogProbe
{
    /// <summary>
    /// Counts the rent-eligible tasks of every requested group and finds the oldest one.
    /// </summary>
    /// <param name="targets">The groups to measure; empty means "nothing to report".</param>
    /// <param name="cancellationToken">A token to cancel the measurement.</param>
    /// <returns>
    /// One entry per requested group, including a zero-count group — an empty queue is a zero, not an
    /// absent entry. An empty result is reserved for "this probe has nothing to say", which the gauges
    /// publish as a missing series and an operator reads as "cannot tell".
    /// </returns>
    ValueTask<IReadOnlyList<OutboxBacklogEntry>> GetBacklogAsync(
        IReadOnlyCollection<OutboxBacklogTarget> targets,
        CancellationToken cancellationToken = default);
}
