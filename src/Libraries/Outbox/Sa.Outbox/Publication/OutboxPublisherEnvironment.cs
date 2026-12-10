using Sa.Outbox.PlugServices;
using Sa.Outbox.Telemetry;

namespace Sa.Outbox.Publication;

/// <summary>
/// The provider-specific wiring of one publisher instance: the registry of the scope's provider
/// (when one is installed), the telemetry sink, and the scope key reported on the storage span when
/// no registry exists. Bundled so the publisher constructor stays inside the analyser's parameter
/// budget and a caller that needs none of it simply omits the argument.
/// </summary>
/// <param name="ProviderRegistry">Registry of the scope's provider; <see langword="null"/> when the scope has none.</param>
/// <param name="Telemetry">Telemetry sink; <see langword="null"/> keeps spans off for this instance.</param>
/// <param name="ScopeKey">Scope key reported on the storage span when no registry exists.</param>
/// <param name="Metrics">Metric sink; <see langword="null"/> keeps the delivery/publish counters silent.</param>
internal sealed record OutboxPublisherEnvironment(
    IOutboxProviderRegistry? ProviderRegistry = null,
    OutboxTelemetry? Telemetry = null,
    string ScopeKey = OutboxScope.DefaultKey,
    OutboxMetrics? Metrics = null);
