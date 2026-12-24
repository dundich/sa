using Sa.Extensions;
using System.Diagnostics;

namespace Sa.Outbox.Telemetry;

/// <summary>Isolates automatic tracing from the consumer's delivery outcome.</summary>
internal readonly struct ConsumerActivity(Activity? activity, Activity? previous) : IDisposable
{
    internal static ConsumerActivity Start<TMessage>(OutboxTelemetry? telemetry, IOutboxContext<TMessage> message)
    {
        if (telemetry?.Options.AutoStartConsumerSpan != true) return default;

        // The parent on the message is remote. It cannot restore the local worker activity.
        Activity? ambient = Activity.Current;
        try
        {
            return new ConsumerActivity(telemetry.StartConsume(message), ambient);
        }
        catch (Exception ex) when (!ex.IsCritical())
        {
            // ActivityStarted can throw after the new activity has become current.
            if (Activity.Current != ambient)
                new ConsumerActivity(Activity.Current, ambient).Dispose();
            return default;
        }
    }

    public void Dispose()
    {
        if (activity is null) return;

        try
        {
            activity.Dispose();
        }
        catch (Exception ex) when (!ex.IsCritical())
        {
            // ActivityStopped can throw before Stop restores the previous activity.
            Activity.Current = previous;
        }
    }
}
