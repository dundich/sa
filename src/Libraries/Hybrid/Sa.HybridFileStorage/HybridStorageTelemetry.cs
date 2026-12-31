using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Sa.HybridFileStorage;

/// <summary>Listener names for the built-in BCL traces and metrics. One operation is one provider attempt.</summary>
public static class HybridStorageTelemetry
{
    /// <summary>Register with AddSource and AddMeter.</summary>
    public const string Name = "Sa.HybridFileStorage";

    private static readonly ActivitySource Source = new(Name);
    private static readonly Meter Meter = new(Name);
    private static readonly Counter<long> Operations = Meter.CreateCounter<long>("sa.hybrid.operations");
    private static readonly Counter<long> Failovers = Meter.CreateCounter<long>("sa.hybrid.failovers");
    private static readonly Counter<long> Errors = Meter.CreateCounter<long>("sa.hybrid.errors");
    private static readonly Counter<long> Bytes = Meter.CreateCounter<long>("sa.hybrid.bytes", "By");
    private static readonly Histogram<double> Duration = Meter.CreateHistogram<double>("sa.hybrid.duration", "s");

    private static bool AttemptsEnabled => Source.HasListeners() || Operations.Enabled || Errors.Enabled || Duration.Enabled || Failovers.Enabled;
    internal static bool Enabled => AttemptsEnabled || Bytes.Enabled;

    internal static Attempt? Begin(string operation, string provider, bool retry, CancellationToken token)
        => AttemptsEnabled
            ? new Attempt(operation, provider, retry, token)
            : null;

    internal static CountingStream? CountBytes(Stream stream, string operation, string provider)
        => Bytes.Enabled ? new CountingStream(stream, operation, provider) : null;

    internal static void RecordBytes(long count, string operation, string provider)
        => Add(Bytes, count, new TagList { { "operation", operation }, { "storage.type", provider } });

    // Listener callbacks run synchronously inside the provider retry loop.
    private static void Add(Counter<long> counter, long count, in TagList tags)
    {
        try { counter.Add(count, tags); }
        catch (Exception) { /* Observers must not change provider results. */ }
    }

    private static Activity? Start(string operation, Activity? previous)
    {
        try { return Source.StartActivity("file." + operation, ActivityKind.Client); }
        catch (Exception)
        {
            // ActivityStarted can throw after the new activity has become current.
            if (Activity.Current is { } current && current != previous && current.Source == Source)
                Stop(current, previous);
            return null;
        }
    }

    private static void Stop(Activity activity, Activity? previous)
    {
        try { activity.Dispose(); }
        catch (Exception)
        {
            // ActivityStopped can throw before the runtime restores the parent.
            if (Activity.Current == activity) Activity.Current = previous;
        }
    }

    internal sealed class Attempt : IDisposable
    {
        private readonly Activity? _previous = Activity.Current;
        private readonly Activity? _activity;
        private readonly long _start = Stopwatch.GetTimestamp();
        private readonly CancellationToken _token;
        private readonly string _operation;
        private readonly string _provider;
        private string? _outcome;

        public Attempt(string operation, string provider, bool retry, CancellationToken token)
        {
            _operation = operation;
            _provider = provider;
            _token = token;
            _activity = Start(operation, _previous);
            _activity?.SetTag("storage.type", provider);
            _activity?.SetTag("storage.failover", retry);
            if (retry) Add(Failovers, 1, new TagList { { "operation", operation }, { "storage.type", provider } });
        }

        public void Complete(bool missing) => _outcome = missing ? "not_found" : "success";

        public void Dispose()
        {
            string outcome = _outcome ?? (_token.IsCancellationRequested ? "cancelled" : "error");
            TagList tags = new() { { "operation", _operation }, { "storage.type", _provider }, { "outcome", outcome } };
            _activity?.SetTag("outcome", outcome);
            if (outcome == "error")
            {
                _activity?.SetStatus(ActivityStatusCode.Error);
                Add(Errors, 1, tags);
            }

            Add(Operations, 1, tags);
            try { Duration.Record(Stopwatch.GetElapsedTime(_start).TotalSeconds, tags); }
            catch (Exception) { /* Observers must not change provider results. */ }
            if (_activity != null) Stop(_activity, _previous);
        }
    }
}
