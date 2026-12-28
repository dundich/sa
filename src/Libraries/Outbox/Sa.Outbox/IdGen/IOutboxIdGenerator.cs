namespace Sa.Outbox.IdGen;

/// <summary>Creates outbox message ids.</summary>
/// <remarks>
/// The publisher uses this generator for fallback trace IDs. Implementations must be thread-safe.
/// PostgreSQL assigns its own message sequence during COPY.
/// </remarks>
public interface IOutboxIdGenerator
{
    /// <summary>Creates a new id for a message created at <paramref name="timestamp"/>.</summary>
    /// <param name="timestamp">The message creation time.</param>
    /// <returns>A unique, time-ordered id.</returns>
    Guid GenId(DateTimeOffset timestamp);
}
