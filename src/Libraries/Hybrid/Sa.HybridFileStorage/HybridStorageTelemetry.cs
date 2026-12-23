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

    internal static Attempt? Begin(string operation, string provider, bool retry, CancellationToken token)
        => Source.HasListeners() || Operations.Enabled || Errors.Enabled || Duration.Enabled || Failovers.Enabled
            ? new Attempt(operation, provider, retry, token)
            : null;

    internal static CountingStream? CountBytes(Stream stream, string operation, string provider)
        => Bytes.Enabled ? new CountingStream(stream, operation, provider) : null;

    internal static void RecordBytes(long count, string operation, string provider)
        => Bytes.Add(count, new("operation", operation), new("storage.type", provider));

    internal sealed class Attempt : IDisposable
    {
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
            _activity = Source.StartActivity("file." + operation, ActivityKind.Client);
            _activity?.SetTag("storage.type", provider);
            _activity?.SetTag("storage.failover", retry);
            if (retry) Failovers.Add(1, new("operation", operation), new("storage.type", provider));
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
                Errors.Add(1, tags);
            }

            Operations.Add(1, tags);
            Duration.Record(Stopwatch.GetElapsedTime(_start).TotalSeconds, tags);
            _activity?.Dispose();
        }
    }
}
