namespace Sa.Outbox.IdGen;

/// <summary>Creates outbox message ids.</summary>
/// <remarks>
/// The same generator is used by the publisher for the per-message trace id and by a provider for
/// its storage-side message identity (for example PostgreSQL's <c>msg_id</c>). A provider that
/// orders or indexes by that identity requires <b>unique, time-ordered</b> values: PostgreSQL's
/// legacy <c>WithMinOffset</c> floor resolution compares ids, so an implementation that ignores
/// the supplied timestamp or repeats a value breaks it. The generator must also be
/// thread-safe — a publisher can call it concurrently.
/// </remarks>
public interface IOutboxIdGenerator
{
    /// <summary>Creates a new id for a message created at <paramref name="timestamp"/>.</summary>
    /// <param name="timestamp">The message creation time.</param>
    /// <returns>A unique, time-ordered id.</returns>
    Guid GenId(DateTimeOffset timestamp);
}
