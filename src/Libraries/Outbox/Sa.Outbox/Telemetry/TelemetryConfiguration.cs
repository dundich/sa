using Microsoft.Extensions.DependencyInjection;

namespace Sa.Outbox.Telemetry;

internal sealed record TelemetryConfiguration(OutboxTelemetryOptions? Settings)
{
    internal static OutboxTelemetryOptions Resolve(IServiceProvider services)
    {
        var options = services.GetService<OutboxTelemetryOptions>();
        foreach (var registration in services.GetServices<TelemetryConfiguration>())
        {
            var next = registration.Settings;
            if (next == null) continue;
            if (options != null && !Equivalent(options, next))
                throw new InvalidOperationException("Outbox telemetry is shared. Configure identical settings or declare Telemetry only once.");
            options = next;
        }
        return options ?? new();
    }

    private static bool Equivalent(OutboxTelemetryOptions a, OutboxTelemetryOptions b) =>
        a.Enabled == b.Enabled && a.ApplicationName == b.ApplicationName && a.MeterName == b.MeterName &&
        a.SourceName == b.SourceName && a.PublishSpanName == b.PublishSpanName && a.StoreSpanName == b.StoreSpanName &&
        a.MessageSpanName == b.MessageSpanName && a.AutoStartConsumerSpan == b.AutoStartConsumerSpan &&
        a.PropagateWithoutListener == b.PropagateWithoutListener;
}
