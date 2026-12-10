namespace Sa.Outbox.Delivery;

/// <summary>
/// Read-mostly view of the registered consumer groups, used by the metrics refresh loop.
/// </summary>
/// <remarks>
/// Separate from <see cref="IOutboxConsumerManager"/> on purpose: the manager's public string
/// overloads address the default provider and fail when an id is ambiguous, while the metrics need
/// every (provider, group) pair. Keeping the enumeration internal avoids growing the public
/// surface for a diagnostics-only need.
/// </remarks>
internal interface IOutboxConsumerGroupCatalog
{
    /// <summary>Returns every registered provider + group pair.</summary>
    /// <returns>A snapshot of the registry keys.</returns>
    IReadOnlyCollection<OutboxGroupKey> GetGroupKeys();

    /// <summary>Returns the current settings snapshot of one group.</summary>
    /// <param name="key">The provider + group identity.</param>
    /// <returns>The settings, or <see langword="null"/> when the group is not registered.</returns>
    OutboxConsumerSettings? GetSettings(OutboxGroupKey key);
}
