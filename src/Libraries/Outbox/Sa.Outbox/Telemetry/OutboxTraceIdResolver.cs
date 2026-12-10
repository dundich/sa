using Sa.Outbox.IdGen;
using System.Diagnostics;

namespace Sa.Outbox.Telemetry;

/// <summary>
/// Chooses the trace id one outbox message is stored with.
/// </summary>
/// <remarks>
/// The precedence is explicit call argument, message metadata (or
/// <see cref="IOutboxPublishable.GetTraceId"/>), the ambient W3C activity, then a generated v7 id.
/// The ambient id is a fallback, not an override: an id the caller set explicitly must survive a
/// publish that happens inside a request.
/// </remarks>
internal static class OutboxTraceIdResolver
{
    /// <summary>Resolves the trace id for one message.</summary>
    /// <param name="explicitTraceId">A call-level id; <see langword="null"/> or empty means "not supplied".</param>
    /// <param name="messageTraceId">The id resolved from message metadata.</param>
    /// <param name="ambientTraceId">The W3C trace id of the publish span or surrounding activity.</param>
    /// <param name="idGenerator">Generates the id when no source supplied one.</param>
    /// <param name="now">The publish timestamp used for a generated v7 id.</param>
    /// <returns>A non-empty trace id.</returns>
    public static Guid Resolve(
        Guid? explicitTraceId,
        Guid messageTraceId,
        Guid ambientTraceId,
        IOutboxIdGenerator idGenerator,
        DateTimeOffset now)
    {
        Guid traceId = explicitTraceId.GetValueOrDefault();

        if (traceId == Guid.Empty)
            traceId = messageTraceId;

        if (traceId == Guid.Empty)
            traceId = ambientTraceId;

        // An unspecified trace id is generated once, here, so every provider receives a non-empty
        // value and a caller that supplied its own id keeps it across retries.
        if (traceId == Guid.Empty)
            traceId = idGenerator.GenId(now);

        return traceId;
    }

    /// <summary>
    /// Reads the W3C trace id of the publish span, falling back to <see cref="Activity.Current"/>
    /// when the outbox emitted no span of its own.
    /// </summary>
    /// <param name="activity">The span started by the outbox, if any.</param>
    /// <returns>The W3C trace id, or <see cref="Guid.Empty"/> when there is no ambient W3C activity.</returns>
    public static Guid ResolveAmbient(Activity? activity)
        => OutboxTraceIds.FromActivity(activity ?? Activity.Current);
}
