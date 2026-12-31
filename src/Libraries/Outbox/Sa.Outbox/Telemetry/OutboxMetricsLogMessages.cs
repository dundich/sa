using Microsoft.Extensions.Logging;

namespace Sa.Outbox.Telemetry;

/// <summary>
/// Source-generated log messages of the metrics refresh loop.
/// </summary>
/// <remarks>
/// Generated rather than written as <c>LogWarning(...)</c> calls: the analyzer treats the string
/// overload as a performance defect (CA1848), and the generated delegate is also what keeps the
/// "still failing" debug line free while it is filtered out.
/// </remarks>
internal static partial class OutboxMetricsLogMessages
{
    [LoggerMessage(
        EventId = 2103,
        Level = LogLevel.Warning,
        Message = "The outbox backlog probe of provider '{ProviderKey}' failed; the last sample stays published.")]
    public static partial void BacklogProbeFailed(ILogger logger, string providerKey, Exception exception);

    [LoggerMessage(
        EventId = 2104,
        Level = LogLevel.Debug,
        Message = "The outbox backlog probe of provider '{ProviderKey}' is still failing.")]
    public static partial void BacklogProbeStillFailing(ILogger logger, string providerKey, Exception exception);

    [LoggerMessage(
        EventId = 2105,
        Level = LogLevel.Warning,
        Message = "The outbox backlog refresh loop failed; retrying on the next tick.")]
    public static partial void BacklogRefreshFailed(ILogger logger, Exception exception);

    [LoggerMessage(
        EventId = 2106,
        Level = LogLevel.Warning,
        Message = "An outbox metric listener failed while recording '{Instrument}'.")]
    public static partial void ListenerFailed(ILogger logger, string instrument, Exception exception);

    [LoggerMessage(EventId = 2107, Level = LogLevel.Warning,
        Message = "Outbox sampler {Operation} failed for provider '{ProviderKey}'.")]
    public static partial void SamplerFailed(ILogger logger, string providerKey, string operation, Exception exception);
}
