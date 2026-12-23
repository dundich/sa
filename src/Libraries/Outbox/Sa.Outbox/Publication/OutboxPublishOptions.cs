namespace Sa.Outbox.Publication;

/// <summary>Immutable parameters shared by single and batch publication.</summary>
/// <param name="TraceId">A correlation id overriding message metadata for every message in the call.
/// Empty uses metadata, the ambient W3C activity, then a generated UUID v7.</param>
/// <param name="Context">Provider-specific write context, or null for auto-commit.
/// PostgreSQL accepts an NpgsqlTransaction. Unsupported contexts are rejected before writes.</param>
public readonly record struct OutboxPublishOptions(Guid TraceId = default, object? Context = null);
