using System.Diagnostics;

namespace Sa.Outbox.Telemetry;

/// <summary>
/// Converts between the outbox <see cref="Guid"/> trace id and the W3C trace id used by
/// OpenTelemetry, <c>traceparent</c> headers and trace backends.
/// </summary>
/// <remarks>
/// <para>
/// Both are 128 bits, so the conversion is lossless — but only through the hexadecimal
/// representation. The W3C trace id is sixteen opaque bytes in big-endian order, while
/// <see cref="Guid.ToByteArray()"/> returns a mixed-endian layout; converting through bytes silently
/// reorders the id. <see cref="Guid.ToString(string)"/> with <c>"N"</c> produces exactly the
/// 32-character form a trace backend expects, and the same form parses back into the same
/// <see cref="Guid"/>.
/// </para>
/// <para>
/// A trace id that came from another system is not a UUID: it has no meaningful version or ordering,
/// so never inspect <see cref="Guid.Version"/> for one. Only ids the outbox generates itself are v7.
/// </para>
/// </remarks>
public static class OutboxTraceIds
{
    /// <summary>
    /// Formats a trace id in the 32-character <c>"N"</c> form used by W3C, OpenTelemetry and the
    /// trace-id field of a trace backend.
    /// </summary>
    /// <param name="traceId">The trace id.</param>
    /// <returns>The 32 lowercase hex characters, or an empty string for <see cref="Guid.Empty"/>.</returns>
    public static string ToHex(Guid traceId)
        => traceId == Guid.Empty ? string.Empty : traceId.ToString("N");

    /// <summary>
    /// Converts an activity trace id (W3C) to the outbox <see cref="Guid"/>.
    /// </summary>
    /// <param name="traceId">The activity trace id.</param>
    /// <returns>The equivalent <see cref="Guid"/>, or <see cref="Guid.Empty"/> for an all-zero id.</returns>
    public static Guid ToGuid(ActivityTraceId traceId)
        => traceId == default ? Guid.Empty : Guid.ParseExact(traceId.ToHexString(), "N");

    /// <summary>
    /// Converts the outbox <see cref="Guid"/> back to an activity trace id (W3C).
    /// </summary>
    /// <param name="traceId">The trace id.</param>
    /// <returns>The equivalent <see cref="ActivityTraceId"/>, or <c>default</c> for
    /// <see cref="Guid.Empty"/> (an all-zero trace id is invalid in W3C).</returns>
    public static ActivityTraceId ToActivityTraceId(Guid traceId)
        => traceId == Guid.Empty
            ? default
            : ActivityTraceId.CreateFromString(ToHex(traceId).AsSpan());

    /// <summary>
    /// Reads the W3C trace id of an activity.
    /// </summary>
    /// <param name="activity">The activity, usually <see cref="Activity.Current"/>.</param>
    /// <returns>
    /// The trace id, or <see cref="Guid.Empty"/> when <paramref name="activity"/> is
    /// <see langword="null"/> or uses the legacy hierarchical id format (whose trace id is not a
    /// valid W3C trace id).
    /// </returns>
    public static Guid FromActivity(Activity? activity)
        => activity is { IdFormat: ActivityIdFormat.W3C } ? ToGuid(activity.TraceId) : Guid.Empty;

    /// <summary>
    /// Parses a trace id from its hexadecimal form, accepting both the 32-character W3C form
    /// (<c>4bf92f3577b34da6a3ce929d0e0e4736</c>) and the 36-character GUID form with hyphens.
    /// </summary>
    /// <param name="value">The value to parse, for example an <c>X-Trace-Id</c> header.</param>
    /// <param name="traceId">The parsed id, or <see cref="Guid.Empty"/> when parsing fails.</param>
    /// <returns><see langword="true"/> when the value is a non-zero 128-bit trace id.</returns>
    /// <remarks>
    /// A 64-bit id is deliberately rejected instead of being padded or hashed: the result would be
    /// unusable for a lookup in the system that emitted it. The all-zero id is rejected as well,
    /// because W3C requires a non-zero trace id and the rest of this class treats
    /// <see cref="Guid.Empty"/> as "no trace".
    /// </remarks>
    public static bool TryFromHex(string? value, out Guid traceId)
    {
        traceId = Guid.Empty;

        if (string.IsNullOrWhiteSpace(value))
            return false;

        ReadOnlySpan<char> span = value.AsSpan().Trim();

        if (span.Length == 32)
            return Guid.TryParseExact(span, "N", out traceId) && traceId != Guid.Empty;

        if (span.Length == 36)
            return Guid.TryParseExact(span, "D", out traceId) && traceId != Guid.Empty;

        return false;
    }

    /// <summary>
    /// Parses a trace id from its hexadecimal form, throwing when the value is not a 128-bit id.
    /// </summary>
    /// <param name="value">The value to parse.</param>
    /// <returns>The parsed trace id.</returns>
    /// <exception cref="FormatException">The value is not a non-zero 128-bit id (32 hexadecimal
    /// characters in W3C form or a GUID with hyphens).</exception>
    public static Guid FromHex(string value)
        => TryFromHex(value, out Guid traceId)
            ? traceId
            : throw new FormatException(
                $"'{value}' is not a valid trace id. Expected 32 hexadecimal characters (the " +
                "W3C trace-id form) or a non-zero GUID with hyphens.");

    /// <summary>
    /// Builds an <see cref="ActivityContext"/> that continues an existing trace, for starting a
    /// consumer span in the trace id the message was published in.
    /// </summary>
    /// <param name="traceId">The message trace id.</param>
    /// <param name="flags">The trace flags; sampled by default.</param>
    /// <returns>
    /// A parent context carrying <paramref name="traceId"/> and a fresh placeholder span id, since the
    /// outbox does not store the publishing span id.
    /// </returns>
    /// <exception cref="ArgumentException"><paramref name="traceId"/> is <see cref="Guid.Empty"/>,
    /// which has no valid W3C representation.</exception>
    public static ActivityContext ToParentContext(
        Guid traceId,
        ActivityTraceFlags flags = ActivityTraceFlags.Recorded)
    {
        if (traceId == Guid.Empty)
        {
            throw new ArgumentException(
                "An empty trace id cannot be a W3C parent. Start a root span instead.",
                nameof(traceId));
        }

        return new ActivityContext(ToActivityTraceId(traceId), ActivitySpanId.CreateRandom(), flags);
    }
}
